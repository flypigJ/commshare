// Windows .NET Framework bootstrapper adapted from this workspace's CommShare launcher.
// Keep the native desktop apphost so Windows can prompt for a missing .NET 10 Desktop Runtime.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("HuaweiShare")]
[assembly: AssemblyProduct("HuaweiShare")]
[assembly: AssemblyDescription("华为分享 · 独立桌面端")]
[assembly: AssemblyVersion("1.4.0.0")]
[assembly: AssemblyInformationalVersion("1.4")]

internal static class Program
{
    private static readonly Assembly Self = Assembly.GetExecutingAssembly();

    // Preserve literal arguments, including a quoted directory ending in a backslash.
    private static string Quote(string value)
    {
        var result = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            result.Append('\\', c == '"' ? 2 * slashes + 1 : slashes);
            result.Append(c);
            slashes = 0;
        }
        return result.Append('\\', 2 * slashes).Append('"').ToString();
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--elevated-engine") return 2;
        bool check = args.Length > 0 && (args[0] == "--check-package" || args[0] == "--self-test" || args[0] == "--verify-nearby-radio");
        try
        {
            string root = check ? Path.GetTempPath() :
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (String.IsNullOrEmpty(root)) throw new IOException("无法访问本地应用数据目录。");
            string directory;
            using (var files = Self.GetManifestResourceStream("files.sha256"))
            {
                if (files == null) throw new InvalidDataException("缺少组件清单。");
                string id = Digest(files).Substring(0, 24);
                files.Position = 0;
                using (var gate = new Mutex(false, @"Local\HuaweiShareLocal.Unpack." + id))
                {
                    try { gate.WaitOne(); } catch (AbandonedMutexException) { }
                    try
                    {
                        directory = Child(Child(Child(root, "HuaweiShareLocal"), "runtime"), id);
                        EnsurePackage(directory, files);
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            var start = new ProcessStartInfo(Path.Combine(directory, "HuaweiShare.exe"))
            {
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false,
                Arguments = String.Join(" ", Array.ConvertAll(args, Quote))
            };
            start.EnvironmentVariables["HUAWEISHARE_LOCAL_LAUNCHER"] = Self.Location;
            using (var app = Process.Start(start))
            {
                if (app == null) throw new IOException("无法启动华为分享。");
                if (!check) return 0;
                app.WaitForExit();
                return app.ExitCode;
            }
        }
        catch (Exception error)
        {
            if (check) Console.Error.WriteLine(error.Message);
            else MessageBox.Show(error.Message, "华为分享", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static string Child(string parent, string name)
    {
        string path = Path.Combine(parent, name);
        var info = Directory.CreateDirectory(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("组件目录不能是链接。");
        return path;
    }

    private static string Digest(Stream input)
    {
        using (var sha = new SHA256Cng())
            return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
    }

    private sealed class Part
    {
        public string Path, Hash;
        public int Size;
    }

    private static bool Matches(Part part)
    {
        if (!File.Exists(part.Path)) return false;
        if ((File.GetAttributes(part.Path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("组件文件不能是链接。");
        using (var stream = new FileStream(part.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.SequentialScan))
            return stream.Length == part.Size && Digest(stream) == part.Hash;
    }

    [DllImport("cabinet.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr allocator, out IntPtr handle);

    [DllImport("cabinet.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool Decompress(IntPtr handle, byte[] input, UIntPtr length,
        [Out] byte[] output, UIntPtr capacity, out UIntPtr written);

    [DllImport("cabinet.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseDecompressor(IntPtr handle);

    private static void Expand(Part part, Stream output)
    {
        using (var data = Self.GetManifestResourceStream("part." + part.Hash))
        {
            if (data == null || data.Length > part.Size) throw new InvalidDataException("组件缺失。");
            if (data.Length == part.Size) { data.CopyTo(output); return; }
            var compressed = new byte[(int)data.Length];
            int count = 0;
            while (count < compressed.Length)
            {
                int n = data.Read(compressed, count, compressed.Length - count);
                if (n == 0) throw new EndOfStreamException();
                count += n;
            }
            const uint Lzms = 5;
            IntPtr decoder;
            if (!CreateDecompressor(Lzms, IntPtr.Zero, out decoder))
                throw new System.ComponentModel.Win32Exception();
            try
            {
                var bytes = new byte[part.Size];
                UIntPtr written;
                if (!Decompress(decoder, compressed, (UIntPtr)count, bytes, (UIntPtr)part.Size, out written) ||
                    written.ToUInt64() != (ulong)part.Size) throw new InvalidDataException("组件解压失败。");
                output.Write(bytes, 0, bytes.Length);
            }
            finally { CloseDecompressor(decoder); }
        }
    }

    private static void EnsurePart(Part part, string staging)
    {
        if (Matches(part)) return;
        // A power loss must not leave an unexpected file in a runnable directory.
        string temp = Path.Combine(staging, Path.GetRandomFileName());
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, 65536, FileOptions.SequentialScan))
            {
                Expand(part, output);
                output.Position = 0;
                if (Digest(output) != part.Hash) throw new InvalidDataException("组件校验失败。");
            }
            if (File.Exists(part.Path)) File.Replace(temp, part.Path, null);
            else File.Move(temp, part.Path);
        }
        finally { File.Delete(temp); }
    }

    private static void EnsurePackage(string root, Stream manifest)
    {
        var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var partsToCheck = new List<Part>();
        bool hasEntry = false;
        using (var reader = new StreamReader(manifest, Encoding.UTF8))
        {
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                int split = line.IndexOf(' ', 65);
                int size;
                if (split <= 65 || line[64] != ' ' || !Int32.TryParse(line.Substring(65, split-65),
                    NumberStyles.None, CultureInfo.InvariantCulture, out size))
                    throw new InvalidDataException("组件清单无效。");
                string hash = line.Substring(0, 64);
                string relative = line.Substring(split + 1);
                if (relative == "HuaweiShare.exe") hasEntry = true;
                string[] parts = relative.Split('/');
                string parent = root;
                for (int i = 0; i < parts.Length; i++)
                {
                    string name = parts[i];
                    if (name.Length == 0 || name == "." || name == ".." ||
                        name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new InvalidDataException("组件路径无效。");
                    if (i < parts.Length - 1) parent = Child(parent, name);
                }
                string path = Path.Combine(parent, parts[parts.Length - 1]);
                if (!expected.Add(path)) throw new InvalidDataException("组件清单重复。");
                partsToCheck.Add(new Part { Path = path, Hash = hash, Size = size });
            }
        }
        if (!hasEntry) throw new InvalidDataException("缺少华为分享主程序。");
        // A small bounded pool overlaps large reads and decompression. Each
        // resource is independent, and no user process starts before all checks.
        string staging = Path.GetDirectoryName(root);
        partsToCheck.Sort((a,b) => b.Size.CompareTo(a.Size));
        try
        {
            Parallel.ForEach(partsToCheck, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(3, Environment.ProcessorCount) },
                part => EnsurePart(part, staging));
        }
        catch (AggregateException error) { throw error.Flatten().InnerExceptions[0]; }
        RejectExtraFiles(root, expected);
    }

    private static void RejectExtraFiles(string directory, HashSet<string> expected)
    {
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("组件目录包含链接。");
            if (item is DirectoryInfo) RejectExtraFiles(item.FullName, expected);
            else if (!expected.Contains(item.FullName))
                throw new IOException("请关闭应用并清理组件缓存：" + directory);
        }
    }
}
