using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class PreparedEngine
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static async Task<int> RunAsync(Guid ticket, int ownerPid, Func<string[], CancellationToken, Task<int>> run)
    {
        using var pipe = new NamedPipeClientStream(".", "CommShare-" + ticket.ToString("N"), PipeDirection.InOut,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(8000);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint actual) || actual != ownerPid) return 4;
        using var owner = Process.GetProcessById(ownerPid);
        if (owner.SessionId != Process.GetCurrentProcess().SessionId) return 4;
        await pipe.WriteAsync(new byte[] { 1 });
        byte[] command = new byte[1];
        Task<int>? active = null;
        Guid session = default;
        string directory = HwCommShare.Independent.ProductStorage.PreparedSession;
        // Npcap may still need installing when the desktop opens.
        FileStream? verifiedWintunLock = ProductShareSession.TryPreVerifyWintun();
        HwCommShare.Independent.MemoryTrimmer.TrimWorkingSet(compactLoh: true);
        void Stop()
        {
            if (active is { IsCompleted: false }) File.WriteAllText(Path.Combine(directory, $"{session:N}.stop"), "");
        }
        try
        {
            while (await pipe.ReadAsync(command) != 0)
            {
                if (command[0] == 2) { Stop(); continue; }
                if (command[0] is 4 or 5 or 6)
                {
                    if (active is { IsCompleted: false })
                    {
                        string mode = command[0] switch { 5 => "wifi", 6 => "phone", _ => "auto" };
                        string routeFile = Path.Combine(directory, $"{session:N}.route");
                        string tmp = routeFile + ".tmp";
                        try
                        {
                            File.WriteAllText(tmp, mode);
                            File.Move(tmp, routeFile, overwrite: true);
                        }
                        catch (IOException) { }
                    }
                    continue;
                }
                if (command[0] != 1) return 4;
                byte[] bytes = new byte[16];
                await pipe.ReadExactlyAsync(bytes);
                if (active is { IsCompleted: false }) await active;
                session = new Guid(bytes);
                active = ProductShareSession.RunAsync(session, run, directory,
                    wintunPreVerified: verifiedWintunLock is not null);
                _ = active.ContinueWith(_ => HwCommShare.Independent.MemoryTrimmer.TrimWorkingSet(compactLoh: true), TaskScheduler.Default);
            }
        }
        catch (IOException) { }
        finally { Stop(); if (active is not null) await active; verifiedWintunLock?.Dispose(); }
        return 0;
    }
}
