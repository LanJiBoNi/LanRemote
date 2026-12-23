using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LanRemote.Agent.Capture;
using LanRemote.Agent.Encoding;
using LanRemote.Agent.Input;
using LanRemote.Agent.Net;
using LanRemote.Agent.SystemTools;
using LanRemote.Shared;
using LanRemote.Shared.Diag;
using LanRemote.Shared.Roles;
using LanRemote.Shared.Video;

namespace LanRemote.Agent;

public sealed partial class AgentSession
{
    private bool _clipboardEnabled;
    private string _lastClipboard = string.Empty;

    // ─────────────────────────────── 剪贴板 ───────────────────────────────

    private void ClipboardLoop()
    {
        while (_running)
        {
            Thread.Sleep(400);
            if (!_running) continue;

            try
            {
                string? text = NativeClipboard.GetText();
                if (string.IsNullOrEmpty(text) || text.Length > 200_000) continue;
                if (text == _lastClipboard) continue;

                _lastClipboard = text;
                _conn?.TryWrite(MessageType.Clipboard, ClipboardPayload.Serialize(text));
            }
            catch
            {
                // 剪贴板被其他程序占用，下轮再试
            }
        }
    }
}
