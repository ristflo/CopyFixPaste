using CopyFixPaste.Core;
using CopyFixPaste.Services;
using Microsoft.Win32.SafeHandles;
using Tmds.DBus.Protocol;

namespace CopyFixPaste.Linux.Desktop;

/// <summary>
/// The clipboard through the desktop portal. On Wayland the app that copied keeps the text and hands it over each time
/// another app pastes, so the result stays available only while this app runs and nobody else copies.
/// </summary>
/// <remarks>
/// Wayland has no sequence number. This class counts: one up for every copy by another app, as the desktop reports it,
/// and one up for each own write.
/// </remarks>
internal sealed class PortalClipboard(Portal portal, KeyboardSession session) : IClipboardGateway
{
    private const int ReadAttempts = 3;
    private static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(3);

    private readonly Lock _gate = new();
    private uint _sequence = 1;
    private string? _ownText;
    /// <summary>The formats on the clipboard, or null while the desktop has not reported any.</summary>
    private string[]? _formats;
    private int _transfers;

    public uint SequenceNumber { get { lock (_gate) return _sequence; } }

    /// <summary>How often another app has fetched the text this app put on the clipboard.</summary>
    public int Transfers => Volatile.Read(ref _transfers);

    /// <summary>Starts listening. Call it before the session opens, so that no copy is missed.</summary>
    public async Task StartAsync()
    {
        session.Closed += () => Changed(null);
        await portal.WatchAsync(Portal.Clipboard, "SelectionOwnerChanged",
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                reader.ReadObjectPathAsString();
                return reader.ReadDictionaryOfStringToVariantValue();
            },
            options =>
            {
                if (options.TryGetValue("session_is_owner", out var own) && own.GetBool()) return; // counted in WriteTextAsync
                Changed(options.TryGetValue("mime_types", out var formats)
                    ? (formats.Type == VariantValueType.Struct ? formats.GetItem(0) : formats).GetArray<string>()
                    : []);
            });
        await portal.WatchAsync(Portal.Clipboard, "SelectionTransfer",
            static (Message m, object? _) =>
            {
                var reader = m.GetBodyReader();
                reader.ReadObjectPathAsString();
                return (Format: reader.ReadString(), Serial: reader.ReadUInt32());
            },
            request => _ = Task.Run(() => HandOverAsync(request.Format, request.Serial)));
    }

    private void Changed(string[]? formats)
    {
        lock (_gate)
        {
            _sequence++;
            _ownText = null;
            _formats = formats;
        }
    }

    public async Task<ClipboardReadResult> ReadTextAsync(CancellationToken cancellationToken)
    {
        var handle = await session.OpenAsync();
        for (int attempt = 0; attempt < ReadAttempts; attempt++)
        {
            uint sequence;
            string[]? formats;
            lock (_gate)
            {
                sequence = _sequence;
                if (_ownText is { } own) return new ClipboardReadResult(ClipboardReadStatus.Ok, own, sequence);
                formats = _formats;
            }
            if (ClipboardFormats.TextFormat(formats) is not { } format) return new ClipboardReadResult(ClipboardReadStatus.NoText, null, sequence);

            string? text = null;
            try
            {
                using var pipe = await portal.CallAsync(Portal.Clipboard, "SelectionRead", "os", (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(handle);
                    w.WriteString(format);
                }, ReadPipe);
                text = await Task.Run(() => PipeText.Read(pipe, PipeTimeout), cancellationToken);
            }
            catch (DBusErrorReplyException ex)
            {
                Diagnostics.Log("clipboard", $"read refused: {ex.ErrorName}"); // also for an empty clipboard
            }
            catch (TimeoutException)
            {
                return new ClipboardReadResult(ClipboardReadStatus.Busy, null, sequence);
            }

            // Another copy in the meantime: the text may belong to either, so read again.
            if (SequenceNumber != sequence) continue;
            return text is null ? new ClipboardReadResult(ClipboardReadStatus.NoText, null, sequence)
                : new ClipboardReadResult(ClipboardReadStatus.Ok, text, sequence);
        }
        return new ClipboardReadResult(ClipboardReadStatus.Busy, null, SequenceNumber);
    }

    public async Task<ClipboardWriteResult> WriteTextAsync(string text, uint? expectedSequence, bool includeInHistory, Func<bool>? stillValid)
    {
        uint written = 0;
        string? previous = null;
        try
        {
            var handle = await session.OpenAsync();
            if (stillValid is not null && !stillValid()) return new(ClipboardWriteStatus.Superseded);
            lock (_gate)
            {
                if (expectedSequence is { } expected && expected != _sequence) return new(ClipboardWriteStatus.Changed);
                previous = _ownText;
                _ownText = text; // before the call: an app may fetch it at once
                written = ++_sequence;
            }
            await portal.CallAsync(Portal.Clipboard, "SetSelection", "oa{sv}", (ref MessageWriter w) =>
            {
                w.WriteObjectPath(handle);
                w.WriteDictionary(new Dictionary<string, VariantValue>
                {
                    ["mime_types"] = VariantValue.Array(ClipboardFormats.Offered(includeInHistory)),
                });
            });
            return SequenceNumber == written
                ? new(ClipboardWriteStatus.Written, written)
                : new(ClipboardWriteStatus.Changed);
        }
        catch (Exception ex) when (ex is DBusErrorReplyException or PermissionException)
        {
            Diagnostics.Error("clipboard", ex);
            lock (_gate)
            {
                if (_sequence == written) _ownText = previous;
            }
            return new(ClipboardWriteStatus.Failed);
        }
    }

    /// <summary>Waits until an app has fetched the text more than <paramref name="before"/> times.</summary>
    public async Task<bool> WaitForTransferAsync(int before, TimeSpan timeout, CancellationToken ct)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (Transfers <= before)
        {
            if (TimeProvider.System.GetElapsedTime(start) > timeout) return false;
            await Task.Delay(10, ct);
        }
        return true;
    }

    /// <summary>Another app pastes: hand it the text.</summary>
    private async Task HandOverAsync(string format, uint serial)
    {
        string? text;
        lock (_gate) text = _ownText;
        bool isText = format != ClipboardFormats.HistoryHint;
        bool ok = false;
        try
        {
            var handle = await session.OpenAsync();
            try
            {
                if (text is null) return; // another app copied in the meantime
                using var pipe = await portal.CallAsync(Portal.Clipboard, "SelectionWrite", "ou", (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(handle);
                    w.WriteUInt32(serial);
                }, ReadPipe);
                PipeText.Write(pipe, isText ? text : ClipboardFormats.HistoryHintValue, PipeTimeout);
                ok = true;
            }
            finally
            {
                await portal.CallAsync(Portal.Clipboard, "SelectionWriteDone", "oub", (ref MessageWriter w) =>
                {
                    w.WriteObjectPath(handle);
                    w.WriteUInt32(serial);
                    w.WriteBool(ok);
                });
            }
            if (ok && isText) Interlocked.Increment(ref _transfers);
        }
        catch (Exception ex)
        {
            Diagnostics.Error("clipboard", ex);
        }
    }

    private static SafeFileHandle ReadPipe(Message message, object? state) =>
        message.GetBodyReader().ReadHandle<SafeFileHandle>() ?? throw new IOException("The portal sent no pipe.");
}

/// <summary>The names of clipboard formats on Linux.</summary>
internal static class ClipboardFormats
{
    private static readonly string[] Text = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain"];

    /// <summary>Asks clipboard managers such as KDE's Klipper not to keep the text. Password managers use it too.</summary>
    public const string HistoryHint = "x-kde-passwordManagerHint";
    public const string HistoryHintValue = "secret";

    /// <summary>The best text format on offer. For unknown formats (null), the usual one; null when there is no text.</summary>
    public static string? TextFormat(string[]? offered) =>
        offered is null ? Text[0] : Array.Find(Text, format => offered.Contains(format, StringComparer.OrdinalIgnoreCase));

    public static string[] Offered(bool includeInHistory) => includeInHistory ? Text : [.. Text, HistoryHint];
}
