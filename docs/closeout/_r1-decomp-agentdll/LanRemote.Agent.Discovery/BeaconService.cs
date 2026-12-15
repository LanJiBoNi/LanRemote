using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using LanRemote.Agent.Capture;
using LanRemote.Shared;

namespace LanRemote.Agent.Discovery;

public sealed class BeaconService : IDisposable
{
	private sealed class Sender
	{
		public IPAddress Local { get; }

		public UdpClient Udp { get; }

		public IPEndPoint Target { get; }

		public Sender(IPAddress local, UdpClient udp, IPEndPoint target)
		{
			Local = local;
			Udp = udp;
			Target = target;
		}
	}

	private readonly AgentOptions _options;

	private readonly string _name;

	private readonly Guid _deviceId;

	private readonly DateTime _startedAt = DateTime.UtcNow;

	private Thread? _thread;

	private volatile bool _running;

	private List<Sender> _senders = new List<Sender>();

	private DateTime _sendersAt = DateTime.MinValue;

	private string _sendersLog = "";

	private string _screenLabel = "0x0";

	public Guid DeviceId => _deviceId;

	public string Name => _name;

	public string ScreenLabel => _screenLabel;

	public BeaconService(AgentOptions options)
	{
		_options = options;
		_name = (string.IsNullOrWhiteSpace(options.DisplayName) ? LanRemote.Shared.Discovery.LocalMachineName() : options.DisplayName.Trim());
		_deviceId = DeviceIdentity.Get();
	}

	public void Start()
	{
		if (!_running)
		{
			_running = true;
			_thread = new Thread(Loop)
			{
				IsBackground = true,
				Name = "discovery-beacon"
			};
			_thread.Start();
		}
	}

	private void Loop()
	{
		_running = true;
		while (_running)
		{
			try
			{
				if ((DateTime.UtcNow - _sendersAt).TotalSeconds > 10.0)
				{
					RefreshSenders();
				}
				(int Width, int Height) tuple = CurrentScreenSize();
				int item = tuple.Width;
				int item2 = tuple.Height;
				_screenLabel = $"{item}x{item2}";
				byte[] array = LanRemote.Shared.Discovery.Build(_deviceId, _name, _options.Port, _options.Fps, Capabilities(), item, item2, (long)(DateTime.UtcNow - _startedAt).TotalSeconds);
				foreach (Sender sender in _senders)
				{
					try
					{
						sender.Udp.Send(array, array.Length, sender.Target);
					}
					catch (Exception ex)
					{
						Log.Debug($"广播失败（{sender.Target.Address}）：{ex.Message}");
					}
				}
			}
			catch (Exception ex2)
			{
				Log.Debug("广播异常：" + ex2.Message);
			}
			Thread.Sleep(1000);
		}
	}

	private void RefreshSenders()
	{
		List<Sender> senders = _senders;
		List<Sender> list = new List<Sender>();
		try
		{
			NetworkInterface[] allNetworkInterfaces = NetworkInterface.GetAllNetworkInterfaces();
			foreach (NetworkInterface networkInterface in allNetworkInterfaces)
			{
				if (networkInterface.OperationalStatus != OperationalStatus.Up || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
				{
					continue;
				}
				IPInterfaceProperties iPProperties;
				try
				{
					iPProperties = networkInterface.GetIPProperties();
				}
				catch
				{
					continue;
				}
				foreach (UnicastIPAddressInformation unicastAddress in iPProperties.UnicastAddresses)
				{
					if (unicastAddress.Address.AddressFamily != AddressFamily.InterNetwork)
					{
						continue;
					}
					IPAddress iPv4Mask = unicastAddress.IPv4Mask;
					if (iPv4Mask == null)
					{
						continue;
					}
					byte[] addressBytes = unicastAddress.Address.GetAddressBytes();
					byte[] addressBytes2 = iPv4Mask.GetAddressBytes();
					if (addressBytes.Length != 4 || addressBytes2.Length != 4)
					{
						continue;
					}
					byte[] array = new byte[4];
					for (int j = 0; j < 4; j++)
					{
						array[j] = (byte)(addressBytes[j] | (byte)(~addressBytes2[j]));
					}
					if (array[0] != addressBytes[0] || array[1] != addressBytes[1] || array[2] != addressBytes[2] || array[3] != addressBytes[3])
					{
						try
						{
							UdpClient udp = new UdpClient(new IPEndPoint(unicastAddress.Address, 0))
							{
								EnableBroadcast = true
							};
							list.Add(new Sender(unicastAddress.Address, udp, new IPEndPoint(new IPAddress(array), 8769)));
						}
						catch (Exception ex)
						{
							Log.Debug($"网卡 {unicastAddress.Address} 广播通道建立失败：{ex.Message}");
						}
					}
				}
			}
		}
		catch (Exception ex2)
		{
			Log.Debug("枚举网卡失败：" + ex2.Message);
		}
		if (list.Count == 0)
		{
			try
			{
				UdpClient udp2 = new UdpClient(AddressFamily.InterNetwork)
				{
					EnableBroadcast = true
				};
				list.Add(new Sender(IPAddress.Any, udp2, new IPEndPoint(IPAddress.Parse("255.255.255.255"), 8769)));
			}
			catch (Exception ex3)
			{
				Log.Warn("局域网发现启动失败（不影响远控）：" + ex3.Message);
			}
		}
		_senders = list;
		_sendersAt = DateTime.UtcNow;
		foreach (Sender item in senders)
		{
			try
			{
				item.Udp.Dispose();
			}
			catch
			{
			}
		}
		if (list.Count > 0)
		{
			string text = string.Join("、", list.Select((Sender s) => $"{s.Local}→{s.Target.Address}"));
			if (text != _sendersLog)
			{
				_sendersLog = text;
				Log.Info("局域网发现已启动：" + text);
			}
		}
	}

	private (int Width, int Height) CurrentScreenSize()
	{
		try
		{
			List<MonitorInfo> list = Monitors.Enumerate();
			if (list.Count == 0)
			{
				return (Width: 0, Height: 0);
			}
			int index = Math.Clamp(_options.MonitorIndex, 0, list.Count - 1);
			return (Width: list[index].Width, Height: list[index].Height);
		}
		catch
		{
			return (Width: 0, Height: 0);
		}
	}

	private AgentCapabilities Capabilities()
	{
		AgentCapabilities agentCapabilities = AgentCapabilities.FileTransfer | AgentCapabilities.Gamepad | AgentCapabilities.OutputScaling | AgentCapabilities.SelfDrawnCursor | AgentCapabilities.SelfUpdate | AgentCapabilities.NormalizedMouse;
		if (_options.AllowMonitorPower)
		{
			agentCapabilities |= AgentCapabilities.MonitorPower;
		}
		if (_options.AllowMute)
		{
			agentCapabilities |= AgentCapabilities.AudioMute;
		}
		if (_options.AllowRemoteQuit)
		{
			agentCapabilities |= AgentCapabilities.RemoteQuit;
		}
		return agentCapabilities;
	}

	public void Dispose()
	{
		_running = false;
		foreach (Sender sender in _senders)
		{
			try
			{
				sender.Udp.Dispose();
			}
			catch
			{
			}
		}
		_senders = new List<Sender>();
		try
		{
			_thread?.Join(600);
		}
		catch
		{
		}
	}
}
