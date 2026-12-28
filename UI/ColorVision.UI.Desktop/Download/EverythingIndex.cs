using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ColorVision.UI.Desktop.Download;

// Everything 1.4 SDK, Everything_IPC.h. Use the Unicode WM_COPYDATA protocol directly so
// clients need neither es.exe nor a second copy of the index or a native SDK DLL.
internal static class EverythingIndex
{
    private const int CopyData = 0x004A, QueryW = 2, Reply = 1, MaxResults = 256;
    private static readonly SemaphoreSlim Startup = new(1);
    private static nint Client => FindWindowW("EVERYTHING_TASKBAR_NOTIFICATION", null);

    internal static bool IsAvailable(string configuredPath) => Client != 0 || FindExecutable(configuredPath) != null;

    private static string? FindExecutable(string configuredPath)
    {
        static IEnumerable<string> Candidates(string configured)
        {
            yield return configured;
            foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
                yield return Path.Combine(Environment.GetFolderPath(folder), "Everything", "Everything.exe");
            foreach (string branch in new[] { @"SOFTWARE", @"SOFTWARE\WOW6432Node" })
            {
                using var key = Registry.LocalMachine.OpenSubKey($@"{branch}\Microsoft\Windows\CurrentVersion\Uninstall\Everything");
                if (key?.GetValue("InstallLocation") is string directory)
                    yield return Path.Combine(directory, "Everything.exe");
            }
        }

        try
        {
            foreach (string path in Candidates(configuredPath))
            {
                if (string.IsNullOrWhiteSpace(path) || !LocalPackageSearch.IsLocalDrive(path)
                    || !Path.GetFileName(path).Equals("Everything.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                    continue;
                var info = FileVersionInfo.GetVersionInfo(path);
                if (info.ProductName == "Everything" && info.CompanyName?.StartsWith("voidtools", StringComparison.OrdinalIgnoreCase) == true)
                    return path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception or System.Security.SecurityException) { }
        return null;
    }

    internal static async Task<IReadOnlyList<string>> QueryAsync(string configuredPath, string pattern, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            nint client = await Task.Run(() => GetReadyClientAsync(configuredPath, timeout.Token), timeout.Token).ConfigureAwait(false);
            if (client == 0) return [];
            var completion = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            // One reply window per request. Everything cancels a pending query if the HWND is reused.
            var thread = new Thread(() =>
            {
                try { completion.TrySetResult(Query(client, pattern, timeout.Token)); }
                catch (Exception ex) { completion.TrySetException(ex); }
            }) { IsBackground = true, Name = "Everything IPC" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return await completion.Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            token.ThrowIfCancellationRequested();
            Trace.TraceWarning($"Everything query unavailable: {ex.Message}");
            return [];
        }
    }

    private static async Task<nint> GetReadyClientAsync(string configuredPath, CancellationToken token)
    {
        await Startup.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (Client == 0)
            {
                if (FindExecutable(configuredPath) is not { } path) return 0;
                using var process = Process.Start(new ProcessStartInfo(path, "-startup")
                {
                    UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)
                });
            }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                nint client = Client;
                // WM_USER / EVERYTHING_IPC_IS_DB_LOADED. A cold client returns zero even for real hits.
                if (client != 0 && SendMessageTimeoutW(client, 0x400, 401, 0, 2, 300, out nint ready) != 0 && ready != 0)
                    return client;
                await Task.Delay(120, token).ConfigureAwait(false);
            }
        }
        finally { Startup.Release(); }
    }

    private static unsafe IReadOnlyList<string> Query(nint client, string pattern, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using HwndSource receiver = new(new HwndSourceParameters("ColorVision.Everything") { ParentWindow = -3, WindowStyle = 0 });
        var frame = new DispatcherFrame();
        IReadOnlyList<string> paths = [];
        HwndSourceHook hook = Receive;
        receiver.AddHook(hook);
        using var registration = token.Register(() => frame.Continue = false);
        // Only the temporary message window may receive a reply from a non-elevated tray client.
        ChangeWindowMessageFilterEx(receiver.Handle, CopyData, 1, 0);
        string query = $"file:\"{pattern}\"";
        // EVERYTHING_IPC_QUERYW uses five DWORDs even on x64: reply HWND, id, flags, offset, max.
        byte[] request = new byte[20 + Encoding.Unicode.GetByteCount(query) + 2];
        BitConverter.TryWriteBytes(request, (int)receiver.Handle);
        BitConverter.TryWriteBytes(request.AsSpan(4), Reply);
        BitConverter.TryWriteBytes(request.AsSpan(16), MaxResults);
        Encoding.Unicode.GetBytes(query, request.AsSpan(20));
        fixed (byte* buffer = request)
        {
            var data = new CopyDataStruct { Id = QueryW, Size = request.Length, Data = (nint)buffer };
            if (SendMessageTimeoutW(client, CopyData, receiver.Handle, (nint)(&data), 2, 500, out nint accepted) == 0 || accepted == 0)
                return [];
        }
        Dispatcher.PushFrame(frame);
        GC.KeepAlive(hook);
        token.ThrowIfCancellationRequested();
        return paths;

        nint Receive(nint hwnd, int message, nint sender, nint parameter, ref bool handled)
        {
            if (message != CopyData || parameter == 0) return 0;
            var data = Marshal.PtrToStructure<CopyDataStruct>(parameter);
            if (data.Id != Reply || data.Size is < 28 or > 4194304 || data.Data == 0) return 0;
            paths = ReadResults(new ReadOnlySpan<byte>((void*)data.Data, data.Size));
            frame.Continue = false;
            handled = true;
            return 1;
        }
    }

    internal static IReadOnlyList<string> ReadResults(ReadOnlySpan<byte> data)
    {
        // EVERYTHING_IPC_LISTW: seven DWORDs followed by flag/name/path triples and UTF-16 strings.
        if (data.Length < 28) return [];
        int count = BitConverter.ToInt32(data[20..]);
        if (count is < 0 or > MaxResults || data.Length < 28 + 12 * count) return [];
        List<string> paths = [];
        for (int i = 0; i < count; i++)
        {
            var item = data[(28 + 12 * i)..];
            if (BitConverter.ToInt32(item) != 0) continue;
            string name = ReadString(data, BitConverter.ToInt32(item[4..]), 28 + 12 * count);
            string parent = ReadString(data, BitConverter.ToInt32(item[8..]), 28 + 12 * count);
            if (name.Length == 0 || name != Path.GetFileName(name) || parent.Length == 0) continue;
            paths.Add(Path.Join(parent, name));
        }
        return paths;
    }

    private static string ReadString(ReadOnlySpan<byte> data, int offset, int minOffset)
    {
        if (offset < minOffset || offset >= data.Length || (offset & 1) != 0) return string.Empty;
        var chars = MemoryMarshal.Cast<byte, char>(data[offset..]);
        int length = chars.IndexOf('\0');
        return length is > 0 and < 32768 ? new string(chars[..length]) : string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CopyDataStruct { public nint Id; public int Size; public nint Data; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string className, string? title);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageTimeoutW(nint hwnd, int message, nint wParam, nint lParam, int flags, int timeout, out nint result);

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(nint hwnd, int message, int action, nint changeInfo);
}
