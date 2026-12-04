using System.IO;
using System.Reflection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Primitives;

namespace ClassroomCast.Teacher.Core;

/// <summary>
/// 从程序集嵌入资源提供 wwwroot 静态文件。
/// 按 ".wwwroot.&lt;路径&gt;" 后缀匹配资源名，兼容任何程序集名前缀。
/// </summary>
public class EmbeddedWwwrootProvider : IFileProvider
{
    private static readonly Assembly Asm = Assembly.GetExecutingAssembly();
    private static readonly Lazy<string[]> ResourceNames = new(Asm.GetManifestResourceNames);
    private static bool _dumped;

    public IFileInfo GetFileInfo(string subpath)
    {
        var suffix = ".wwwroot." + subpath.TrimStart('/').Replace('/', '.');
        var name = ResourceNames.Value.FirstOrDefault(
            n => n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        if (name == null)
        {
            DumpResourceNamesOnce(subpath);
            return new NotFoundFileInfo(subpath);
        }
        return new EmbeddedFile(name);
    }

    private static void DumpResourceNamesOnce(string miss)
    {
        if (_dumped) return;
        _dumped = true;
        try
        {
            File.WriteAllText(
                Path.Combine(SettingsStore.DataDir, "resource_debug.log"),
                $"miss: {miss}\n" + string.Join("\n", ResourceNames.Value));
        }
        catch { }
    }

    public IDirectoryContents GetDirectoryContents(string subpath)
        => NotFoundDirectoryContents.Singleton;

    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

    private class EmbeddedFile : IFileInfo
    {
        private readonly string _resourceName;
        public EmbeddedFile(string resourceName) => _resourceName = resourceName;

        public bool Exists => true;
        public bool IsDirectory => false;
        public string Name => _resourceName;
        public string? PhysicalPath => null;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Length
        {
            get
            {
                using var s = Asm.GetManifestResourceStream(_resourceName);
                return s?.Length ?? 0;
            }
        }
        public Stream CreateReadStream() => Asm.GetManifestResourceStream(_resourceName)!;
    }
}
