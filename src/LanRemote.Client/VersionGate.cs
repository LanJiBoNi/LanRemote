using System.IO;
using System.Windows;
using System.Windows.Controls;
using LanRemote.Client.Net;
using LanRemote.Shared;

namespace LanRemote.Client;

/// <summary>
/// 版本闸门：两端版本号对不上时，先盖住整个窗口要一次人工确认，然后由程序自己把另一头换掉。
///
/// 三条规则（就是这一版更新功能的口径）：
///   1. 强制——版本不一致不许直接进画面，先更新；只有更新失败（对端离线、包坏了、对面太老）
///      才把「仍然使用旧版连接」放出来，让人自己承担后果。
///   2. 双向——被控端旧就把被控端包推过去；控制端旧就从被控端把控制端包拉下来换自己。
///   3. 人工干预只有一下——点「立即更新」。之后上传/下载、备份、覆盖、重启、回连、校验版本
///      全部由两端程序自己做完，不需要去另一台机器上动手，也不需要再点第二下。
/// </summary>
public sealed partial class MainWindow
{
    private enum VersionGatePhase
    {
        Idle,
        Asking,
        Working,
        Failed,
    }

    private VersionGatePhase _gatePhase = VersionGatePhase.Idle;
    private string _gateRemoteVersion = string.Empty;  // 对端（被控端）报上来的版本
    private string _gateBypassKey = string.Empty;      // 这一轮允许用旧版连接的那台机器
    private HelloAckMessage? _gateAck;
    private bool _gateWired;
    private Grid? _gateBox;

    /// <summary>握手完成后调用：版本对不上就进闸门，对得上就什么也不做。</summary>
    private void GateCheck(HelloAckMessage ack)
    {
        var gate = EnsureGate();
        string local = VersionStamp.Version;
        string remote = VersionStamp.Normalize(ack.AppVersion);

        _gateAck = ack;
        _gateRemoteVersion = remote;

        // 更新中：回来的这次握手就是"到底是新版本还是老版本"的判据
        if (_gatePhase == VersionGatePhase.Working)
        {
            if (remote.Length > 0 && VersionStamp.Same(remote, local)) GateSucceed(ack);
            else GateFail($"换完之后对端还是 {VersionStamp.DisplayOf(remote)}，替换没有生效");
            return;
        }

        if (remote.Length == 0)
        {
            // 老程序不带版本号：没有可比的东西，硬拦只会让人连不上自己另一台机器
            GateHide();
            Log.Info("对端是没有版本号的老版本，不做版本闸门");
            return;
        }

        if (VersionStamp.Same(remote, local))
        {
            if (GateVisible) Log.Info($"两端版本已对齐：{VersionStamp.Display}");
            GateHide();
            return;
        }

        if (_gateBypassKey.Length > 0 && _gateBypassKey == GateKey())
        {
            GateHide();
            SetStatus($"已连接 · 版本不一致（{VersionStamp.DisplayOf(remote)}）", "#F0B429");
            return;
        }

        GateAsk(ack, local, remote);
    }

    private Grid EnsureGate()
    {
        if (_gateBox != null) return _gateBox;

        _gateBox = Find<Grid>("VersionGate");
        if (_gateWired) return _gateBox;
        _gateWired = true;

        Find<Button>("GateUpdateButton").Click += async (_, _) => await GateRunUpdateAsync();
        Find<Button>("GateDisconnectButton").Click += (_, _) =>
        {
            GateHide();
            Disconnect("已断开");
        };
        Find<Button>("GateLaterButton").Click += (_, _) =>
        {
            _gateBypassKey = GateKey();
            GateHide();
            Log.Warn($"用户选择带着版本不一致继续远控：本机 {VersionStamp.Display} / 对端 {VersionStamp.DisplayOf(_gateRemoteVersion)}");
            ShowToast("已按你的选择继续，版本不一致可能出怪问题");
            SetStatus($"已连接 · 版本不一致（{VersionStamp.DisplayOf(_gateRemoteVersion)}）", "#F0B429");
        };

        return _gateBox;
    }

    private bool GateVisible => _gateBox?.Visibility == Visibility.Visible;

    private string GateKey() => $"{_connectedHost}:{_connectedPort}/{_connectedToken}";

    private void GateHide()
    {
        _gatePhase = VersionGatePhase.Idle;
        if (_gateBox != null) _gateBox.Visibility = Visibility.Collapsed;
    }

    /// <summary>连接断开时把闸门收掉，免得下次进来还挂着一块"正在更新"的牌子。
    /// 注意：更新途中的那次断线是预期内的（换包必然断），状态得留着，
    /// 否则重连回来会被当成"新的不一致"，把失败提示又变回一次新的询问。</summary>
    private void GateOnDisconnected()
    {
        _gateAck = null;
        if (_gatePhase == VersionGatePhase.Working) return;
        GateHide();
    }

    private void GateAsk(HelloAckMessage ack, string local, string remote)
    {
        var gate = EnsureGate();
        _gatePhase = VersionGatePhase.Asking;

        bool agentOlder = VersionStamp.Compare(remote, local) < 0;
        string name = string.IsNullOrWhiteSpace(ack.HostName) ? "被控端" : ack.HostName;

        Find<TextBlock>("GateTitle").Text = agentOlder ? "被控端版本较旧" : "本机控制端版本较旧";
        Find<TextBlock>("GateSubtitle").Text = agentOlder
            ? $"{name} 是 {VersionStamp.DisplayOf(remote)} · 本机 {VersionStamp.Display}"
            : $"{name} 是 {VersionStamp.DisplayOf(remote)} · 本机 {VersionStamp.Display}";

        string body;
        var update = Find<Button>("GateUpdateButton");
        var later = Find<Button>("GateLaterButton");
        var notice = Find<Border>("GateNotice");

        notice.Visibility = Visibility.Collapsed;
        later.Visibility = Visibility.Collapsed;
        update.IsEnabled = true;

        if (agentOlder)
        {
            long size = AgentPackageSize();
            body = size > 0
                ? $"版本不一致时画面、键鼠、文件传输都可能对不上，所以先把被控端换掉。\n\n"
                  + $"点「立即更新」会把本机手里这份被控端包（{size} MB）推过去，"
                  + $"它自己备份、覆盖、重启，中途断 5~10 秒，会自动连回来，不用你去那台机器动手。"
                : "本机目录里没有可用的被控端包（LanRemote.Agent.exe），没法自动更新。"
                  + "把那台机器上的程序拷一份到控制端目录再连，或者到那台机器上手动替换。";
            update.Content = "立即更新被控端";
            update.IsEnabled = size > 0 && _agentSupportsSelfUpdate;
        }
        else
        {
            bool hasPackage = !string.IsNullOrWhiteSpace(ack.ClientPackagePath);
            body = hasPackage
                ? $"被控端已经是 {VersionStamp.DisplayOf(remote)}，本机控制端还停在 {VersionStamp.Display}。\n\n"
                  + $"点「立即更新」会从被控端把新包拉下来（{ack.ClientPackageSize / 1024 / 1024} MB），"
                  + $"换掉本机这个 exe 并按原参数重启，窗口会关一下再自己回来。"
                : $"被控端已经是 {VersionStamp.DisplayOf(remote)}，本机控制端还停在 {VersionStamp.Display}，"
                  + "而对端手里没有可用的控制端包，所以这边没法自己换。"
                  + "可以把被控端目录里的 LanRemote.Client.exe 拷到本机替换，或者先临时用旧版进去。";
            update.Content = "立即更新控制端";
            update.IsEnabled = hasPackage;
        }

        Find<TextBlock>("GateBody").Text = body;
        Find<TextBlock>("GateDetail").Text =
            $"被控端 {VersionStamp.DisplayOf(remote)} · 本机 {VersionStamp.Display} · 版本必须一致才能进画面";

        // 连自动更新的条件都没有（对面太老 / 对面没包），那就别把人困在这里
        if (!update.IsEnabled)
        {
            later.Visibility = Visibility.Visible;
            ShowGateNotice(agentOlder
                ? "被控端不支持自己换自己，只能到那台机器上手动替换程序。"
                : "被控端手里没有控制端包，没法自动更新本机。");
        }

        gate.Visibility = Visibility.Visible;
        Log.Warn($"版本闸门：被控端 {VersionStamp.DisplayOf(remote)} / 本机 {VersionStamp.Display}，方向="
                 + (agentOlder ? "更新被控端" : "更新控制端"));
    }

    private long AgentPackageSize()
    {
        string? local = LocalAgentPackage();
        if (local == null) return 0;
        try { return Math.Max(1, new FileInfo(local).Length / 1024 / 1024); } catch { return 0; }
    }

    private void GateWorking(string text)
    {
        _gatePhase = VersionGatePhase.Working;
        var gate = EnsureGate();
        gate.Visibility = Visibility.Visible;

        Find<Button>("GateUpdateButton").IsEnabled = false;
        Find<Button>("GateUpdateButton").Content = "正在更新…";
        Find<Button>("GateLaterButton").Visibility = Visibility.Collapsed;
        Find<Button>("GateDisconnectButton").IsEnabled = false;
        Find<Border>("GateNotice").Visibility = Visibility.Collapsed;
        Find<TextBlock>("GateBody").Text = text;
        Find<TextBlock>("GateDetail").Text = "这一步是程序自己做的：传包 → 备份 → 覆盖 → 重启 → 回连 → 核对版本。";
    }

    private void GateFail(string reason)
    {
        _gatePhase = VersionGatePhase.Failed;
        var gate = EnsureGate();
        gate.Visibility = Visibility.Visible;

        var update = Find<Button>("GateUpdateButton");
        update.IsEnabled = true;
        update.Content = "重试";
        Find<Button>("GateDisconnectButton").IsEnabled = true;
        Find<Button>("GateLaterButton").Visibility = Visibility.Visible;
        ShowGateNotice(reason);
        Log.Warn($"版本闸门：更新失败 —— {reason}");
    }

    private void GateSucceed(HelloAckMessage ack)
    {
        GateHide();
        string name = string.IsNullOrWhiteSpace(ack.HostName) ? "被控端" : ack.HostName;
        Log.Info($"版本已对齐：{name} 与 本机 都是 {VersionStamp.Display}");
        ShowToast($"{name} 已经是 {VersionStamp.Display}，版本对上了");
        SetStatus($"已连接 {name}", "#3ED598");
    }

    private void ShowGateNotice(string text)
    {
        Find<Border>("GateNotice").Visibility = Visibility.Visible;
        Find<TextBlock>("GateNoticeText").Text = text;
    }

    private async Task GateRunUpdateAsync()
    {
        if (_gatePhase is not (VersionGatePhase.Asking or VersionGatePhase.Failed)) return;
        if (_gateAck == null) return;

        bool agentOlder = VersionStamp.Compare(_gateRemoteVersion, VersionStamp.Version) < 0;
        if (agentOlder) await GateUpdateAgentAsync();
        else await GateUpdateClientAsync(_gateAck);
    }

    /// <summary>被控端旧：把本机旁边那份包推过去，它自己换自己。</summary>
    private async Task GateUpdateAgentAsync()
    {
        var session = _session;
        if (session is not { IsConnected: true })
        {
            GateFail("连接已经断了，重新连一次再试");
            return;
        }

        if (!_agentSupportsSelfUpdate)
        {
            GateFail("被控端不支持自己换自己，只能到那台机器上手动替换");
            return;
        }

        if (_fileClient == null)
        {
            GateFail("文件通道还没就绪，稍等一下再点重试");
            return;
        }

        GateWorking("正在把被控端换成本机这一版…");
        await SelfUpdateRemoteAsync(session);

        // 正常情况下重连的握手已经把闸门关掉了；还停在这里就说明它没换成
        if (_gatePhase == VersionGatePhase.Working)
        {
            GateFail("包推过去了，但没等到被控端回到新版本。可以点重试，或到那台机器上看 update.log");
        }
    }

    /// <summary>控制端旧：从被控端拉它手里那份新包，换掉自己再重启。</summary>
    private async Task GateUpdateClientAsync(HelloAckMessage ack)
    {
        string remotePath = ack.ClientPackagePath;
        if (string.IsNullOrWhiteSpace(remotePath))
        {
            GateFail("被控端手里没有控制端包，没法自动更新本机");
            return;
        }

        var fileClient = _fileClient;
        if (fileClient == null)
        {
            GateFail("文件通道还没就绪，稍等一下再点重试");
            return;
        }

        GateWorking("正在从被控端下载新控制端…");

        string dir = fileClient.DownloadDir;
        string name = Path.GetFileName(remotePath);
        string expected = Path.Combine(dir, name);

        try
        {
            Directory.CreateDirectory(dir);
            // 同名文件先删掉：不然落地会变成 "(1).exe"，我们就找不到刚下的那份了
            if (File.Exists(expected)) File.Delete(expected);
        }
        catch (Exception ex)
        {
            GateFail($"准备下载目录失败：{ex.Message}");
            return;
        }

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnProgress(TransferProgress p)
        {
            if (p.Direction != FileDirection.Download) return;
            if (!string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return;
            if (!p.Finished) return;
            done.TrySetResult(!p.Failed);
        }

        fileClient.Progress += OnProgress;
        try
        {
            fileClient.Download(remotePath);

            var finished = await Task.WhenAny(done.Task, Task.Delay(TimeSpan.FromMinutes(3)));
            if (finished != done.Task)
            {
                GateFail("下载超时（对方可能拒绝或网络断了）");
                return;
            }

            if (!done.Task.Result)
            {
                GateFail("下载失败，更新包没拿到");
                return;
            }
        }
        finally
        {
            fileClient.Progress -= OnProgress;
        }

        if (!File.Exists(expected))
        {
            GateFail($"下载完成但没找到文件：{expected}");
            return;
        }

        if (!ClientUpdater.TryBegin(expected, out string detail))
        {
            GateFail(detail);
            return;
        }

        Log.Info($"控制端自更新：{detail}");
        ShowToast("正在替换本机控制端，窗口会关一下再自动回来");

        // 让脚本能等到这个进程退出，再覆盖自己
        await Task.Delay(700);
        Application.Current.Shutdown();
    }
}