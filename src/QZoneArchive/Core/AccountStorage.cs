using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QZoneArchive.Core;

public static class AccountStorage
{
    private static bool Normal(string path) => !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
    private static IEnumerable<string> Children(string folder) => Directory.EnumerateDirectories(folder)
        .Where(d => Normal(d) && File.Exists(Path.Combine(d,"archive.json")) && Normal(Path.Combine(d,"archive.json")));

    public static async Task<int> MergeLegacy(ArchiveState state, string folder, CancellationToken ct)
    {
        int count = 0;
        foreach (var dir in Children(folder))
        {
            var name = Path.GetFileName(dir);
            if (!name.StartsWith("范围-") && !name.StartsWith("验证-")) continue;
            var path = Path.Combine(dir,"archive.json");
            await using var input = File.OpenRead(path);
            var key = Convert.ToHexString(await SHA256.HashDataAsync(input,ct));
            if (state.MergedSources.GetValueOrDefault(name) == key) continue;
            var old = (await ArchiveLibrary.Load(path)).State;
            if (old.Target != state.Target) continue;
            foreach (var pair in old.MediaFiles.Concat(old.Assets))
            {
                ct.ThrowIfCancellationRequested();
                var map = old.Assets.ContainsKey(pair.Key) ? state.Assets : state.MediaFiles;
                if (map.TryGetValue(pair.Key,out var local) && ArchiveLibrary.SafeMediaPath(folder,local) != null) continue;
                if (ArchiveLibrary.SafeMediaPath(dir,pair.Value) is string source)
                    map[pair.Key] = await ArchiveLibrary.CopyMedia(source,folder);
            }
            state.Posts.AddRange(old.Posts);
            ArchiveLibrary.Deduplicate(state);
            state.MergedSources[name] = key;
            count++;
        }
        return count;
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool CreateHardLinkW(string link,string existing,IntPtr reserved);
    [StructLayout(LayoutKind.Sequential)]
    private struct Info
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh, Volume, SizeHigh, SizeLow, Links, High, Low;
    }
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out Info info);
    private static Info Identity(FileStream file) => GetFileInformationByHandle(file.SafeFileHandle,out var info) ? info : throw new IOException("无法读取文件信息");
    public static string Compact(string folder)
    {
        if (!OperatingSystem.IsWindows() || !Normal(folder)) throw new IOException("请选择 Windows 本地档案。");
        using var guard = new FileStream(Path.Combine(folder,".lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        string Account(string dir) {
            using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir,"archive.json")));
            return json.RootElement.GetProperty("Target").GetString() ?? "";
        }
        var target = Account(folder);
        if (target.Length == 0) throw new InvalidDataException("无法识别账号。");
        var dirs = Children(folder).Where(d => Account(d) == target).Prepend(folder);
        var groups = dirs.Select(d => Path.Combine(d,"media")).Where(d => Directory.Exists(d) && Normal(d))
            .SelectMany(d => new DirectoryInfo(d).EnumerateFiles())
            .Where(f => Normal(f.FullName) && f.Length > 0 && new[]{".jpg",".jpeg",".png",".gif",".webp",".mp4",".amr",".mp3"}.Contains(f.Extension.ToLowerInvariant()))
            .GroupBy(f => f.Length).Where(g => g.Count() > 1);
        int linked = 0, skipped = 0; long bytes = 0;
        foreach (var group in groups)
        {
            var seen = new Dictionary<string,string>();
            foreach (var f in group)
            {
                var tmp = f.FullName + "." + Guid.NewGuid().ToString("N") + ".link";
                try
                {
                    using var stream = File.Open(f.FullName,FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
                    var hash = Convert.ToHexString(SHA256.HashData(stream));
                    if (seen.TryAdd(hash,f.FullName)) continue;
                    using var master = File.Open(seen[hash],FileMode.Open,FileAccess.Read,FileShare.Read | FileShare.Delete);
                    var a = Identity(master); var b = Identity(stream);
                    if ((a.Volume,a.High,a.Low) == (b.Volume,b.High,b.Low)) continue;
                    if (!SHA256.HashData(master).SequenceEqual(Convert.FromHexString(hash))) { skipped++; continue; }
                    if (!CreateHardLinkW(tmp,seen[hash],IntPtr.Zero)) { throw new IOException(Marshal.GetLastWin32Error().ToString()); }
                    stream.Dispose(); master.Dispose(); try { File.Move(tmp,f.FullName,true); }
                    finally { if (File.Exists(tmp)) File.Delete(tmp); }
                    linked++; if (b.Links == 1) bytes += group.Key;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Debug.WriteLine(ex.Message); skipped++; }
            }
        }
        return $"合并 {linked} 个重复文件，预计节省 {bytes / 1048576.0:F1} MiB，跳过 {skipped} 个异常文件。";
    }
}
