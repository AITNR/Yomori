using System.Runtime.InteropServices;
using System.Text;

namespace Yomori.Services;

// Resolve only the OS-registered package for the original publisher. No PATH,
// environment overrides, user downloads, alternate accounts or side-by-side DLLs.
internal static class SkydiveRuntime
{
    private const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr names, ref uint length, IntPtr buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder path);

    internal static FileStream Open()
    {
        static CodexFailure Missing() => new("未找到可信的 x64 Codex 桌面版实时组件。请安装或更新桌面版后重试。", CodexIssue.Signaling);
        uint count = 0, chars = 0;
        if (GetPackagesByPackageFamily(Family, ref count, IntPtr.Zero, ref chars, IntPtr.Zero) != 122 ||
            count is 0 or > 32 || chars is 0 or > 65536) throw Missing();
        var names = Marshal.AllocHGlobal(checked((int)(count * (uint)IntPtr.Size + chars * 2)));
        try
        {
            if (GetPackagesByPackageFamily(Family, ref count, names, ref chars, names + (int)count * IntPtr.Size) != 0) throw Missing();
            var candidates = new List<(Version Version, string Name)>();
            for (int i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size));
                if (name?.Split('_') is ["OpenAI.Codex", var v, "x64", "", "2p2nqsd0c76g0"] && Version.TryParse(v, out var version))
                    candidates.Add((version, name));
            }
            var selected = candidates.OrderByDescending(x => x.Version).FirstOrDefault().Name;
            uint length = 32768;
            var path = new StringBuilder((int)length);
            if (selected == null || GetPackagePathByFullName(selected, ref length, path) != 0) throw Missing();
            string root = Path.GetFullPath(path.ToString());
            if (!string.Equals(Path.GetFileName(root), selected, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Directory.GetParent(root)?.Name, "WindowsApps", StringComparison.OrdinalIgnoreCase)) throw Missing();
            string full = Path.Combine(root, "app", "resources", "skydive", "SkydiveRTC.dll");
            if (!File.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw Missing();
            return File.Open(full, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        finally { Marshal.FreeHGlobal(names); }
    }
}
