using System.Text.Json.Nodes;

namespace Workbench.Core;

public sealed record Toolchain(string Family, string Architecture, string Version, string Root,
    string Generator, string Runtime, string? Bin = null, string? C = null, string? Cxx = null,
    string? Make = null, string? Resource = null)
{
    public string Label => $"{Family} · {Architecture} · {Version} · {Runtime} · {Generator}";
}

public sealed record ToolchainScan(string CMake, string CMakeVersion, IReadOnlyList<Toolchain> Candidates,
    IReadOnlyList<string> Diagnostics);

public static class Toolchains
{
    private static readonly string[] Profiles = ["ucrt64", "mingw64", "mingw32", "clang64", "clangarm64"];

    public static async Task<ToolchainScan> ScanAsync(string? importDirectory, bool deep,
        CancellationToken cancellationToken, string? cmakePath = null)
    {
        var work = Path.GetTempPath();
        var cmake = cmakePath is null ? await FindCMakeAsync(cancellationToken) : Path.GetFullPath(cmakePath);
        if (!File.Exists(cmake))
            throw new InvalidOperationException("未找到 CMake。请将 cmake.exe 加入 PATH，或指定其完整路径。");

        var capabilities = await ProcessRunner.RunAsync(cmake!, ["-E", "capabilities"], work, cancellationToken);
        if (capabilities.ExitCode != 0)
            throw new InvalidOperationException($"无法读取 CMake 能力：{capabilities.Error.Trim()}");
        var info = JsonNode.Parse(capabilities.Output)!;
        var generators = info["generators"]!.AsArray().Select(g => g!["name"]!.GetValue<string>()).ToHashSet();
        var result = new List<Toolchain>();
        var diagnostics = new List<string>();

        await FindVisualStudioAsync(result, generators, diagnostics, cancellationToken);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in PathDirectories())
            AddRoot(roots, dir);
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            foreach (var path in new[] { "msys64", "msys2", "mingw64", "mingw32", "LLVM",
                "env/msys64", "Program Files/LLVM", "Program Files/CodeBlocks/MinGW", "tools/msys64" })
                AddRoot(roots, Path.Combine(drive.RootDirectory.FullName, path));
        }
        foreach (var variable in new[] { "MSYS2_ROOT", "MINGW_HOME", "LLVM_HOME" })
            AddRoot(roots, Environment.GetEnvironmentVariable(variable));
        if (!string.IsNullOrWhiteSpace(importDirectory))
        {
            if (!Directory.Exists(importDirectory))
                throw new DirectoryNotFoundException(importDirectory);
            AddRoot(roots, importDirectory);
            if (deep)
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true, IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                };
                foreach (var dir in Directory.EnumerateDirectories(importDirectory, "bin", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddRoot(roots, dir);
                }
            }
        }

        foreach (var bin in roots.Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (generators.Contains("MinGW Makefiles") || generators.Contains("Ninja"))
                {
                    var gcc = await FindGnuAsync(bin, generators, cancellationToken, diagnostics);
                    if (gcc is not null)
                    {
                        result.Add(gcc);
                        if (gcc.Generator == "MinGW Makefiles" && generators.Contains("Ninja") && FindNinja(bin) is { } ninja)
                            result.Add(gcc with { Generator = "Ninja", Make = ninja });
                    }
                }
                if (generators.Contains("Ninja"))
                {
                    var clang = await FindClangAsync(bin, cancellationToken, diagnostics);
                    if (clang is not null)
                        result.Add(clang);
                }
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                diagnostics.Add($"{bin}：{error.Message}");
            }
        }
        if (result.Count == 0)
            diagnostics.Add("没有可用于当前 CMake 的候选。可以导入工具链安装目录，或检查 Visual Studio C++ 组件。");
        return new(cmake!, info["version"]!["string"]!.GetValue<string>(), result, diagnostics);
    }

    public static string? Find(string file) => PathDirectories()
        .Select(dir => Path.Combine(dir, file)).FirstOrDefault(File.Exists);

    private static string VsWhere() => Find("vswhere.exe") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        "Microsoft Visual Studio", "Installer", "vswhere.exe");

    private static async Task<string?> FindCMakeAsync(CancellationToken token)
    {
        var cmake = Find("cmake.exe");
        if (cmake is not null)
            return cmake;
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "CMake", "bin", "cmake.exe");
        if (File.Exists(installed))
            return installed;
        return await FindVisualStudioCMakeAsync(token);
    }

    internal static async Task<string?> FindVisualStudioCMakeAsync(CancellationToken token)
    {
        var vswhere = VsWhere();
        if (!File.Exists(vswhere))
            return null;
        var result = await ProcessRunner.RunAsync(vswhere, ["-products", "*", "-prerelease", "-utf8",
            "-find", @"Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe"], Path.GetTempPath(), token);
        return result.ExitCode == 0
            ? result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(File.Exists)
            : null;
    }

    private static IEnumerable<string> PathDirectories() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(path => Environment.ExpandEnvironmentVariables(path.Trim('"')))
        .Where(Path.IsPathFullyQualified);

    private static void AddRoot(HashSet<string> roots, string? root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return;
        var normal = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        roots.Add(normal);
        if (Directory.Exists(Path.Combine(normal, "bin")))
            roots.Add(Path.Combine(normal, "bin"));
        foreach (var profile in Profiles)
        {
            var path = Path.Combine(normal, profile, "bin");
            if (Directory.Exists(path))
                roots.Add(path);
        }
    }

    private static async Task FindVisualStudioAsync(List<Toolchain> result, HashSet<string> generators,
        List<string> diagnostics, CancellationToken token)
    {
        var vswhere = VsWhere();
        if (!File.Exists(vswhere))
        {
            diagnostics.Add("未找到 Visual Studio Installer 的 vswhere.exe。");
            return;
        }

        var instances = await ProcessRunner.RunAsync(vswhere,
            ["-products", "*", "-prerelease", "-format", "json", "-utf8"],
            Path.GetDirectoryName(vswhere)!, token);
        if (instances.ExitCode != 0)
        {
            diagnostics.Add("vswhere 枚举失败：" + instances.Error.Trim());
            return;
        }

        foreach (var instance in JsonNode.Parse(instances.Output)!.AsArray())
        {
            if (instance?["isComplete"]?.GetValue<bool>() != true)
                continue;
            var root = instance["installationPath"]!.GetValue<string>();
            var version = instance["installationVersion"]!.GetValue<string>();
            var major = version.Split('.')[0];
            var generator = generators.FirstOrDefault(name => name.StartsWith($"Visual Studio {major} ", StringComparison.Ordinal));
            if (generator is null)
            {
                diagnostics.Add($"当前 CMake 没有 Visual Studio {major} 生成器。");
                continue;
            }
            var vc = Path.Combine(root, "VC", "Tools", "MSVC");
            if (!Directory.Exists(vc))
            {
                diagnostics.Add($"Visual Studio {version} 缺少 C++ 编译工具。");
                continue;
            }
            var toolsets = Directory.EnumerateDirectories(vc).ToArray();
            foreach (var arch in new[] { "x64", "x86", "arm64" })
            {
                if (toolsets.Any(toolset => new[] { "Hostx64", "Hostx86", "Hostarm64" }
                    .Any(host => File.Exists(Path.Combine(toolset, "bin", host, arch, "cl.exe")))))
                    result.Add(new("MSVC", arch, version, root, generator, "MSVC"));
            }
        }

        if (result.Count > 0 && !HasWindowsSdk())
            diagnostics.Add("没有在注册的 Windows Kits 目录找到 Windows SDK 头文件和库。请运行验证以获取实际错误。");
    }

    private static bool HasWindowsSdk()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        using var sdk = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows Kits\Installed Roots");
        var defaultRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10");
        var root = sdk?.GetValue("KitsRoot10") as string ?? defaultRoot;
        var include = Path.Combine(root, "Include");
        return Directory.Exists(include) && Directory.EnumerateDirectories(include).Any(dir =>
            File.Exists(Path.Combine(dir, "um", "Windows.h")) &&
            Directory.Exists(Path.Combine(root, "Lib", Path.GetFileName(dir), "um")));
    }

    private static async Task<Toolchain?> FindGnuAsync(string bin, HashSet<string> generators,
        CancellationToken token, List<string> diagnostics)
    {
        var gcc = Path.Combine(bin, "gcc.exe");
        if (!File.Exists(gcc))
            return null;
        var target = await ProcessRunner.RunAsync(gcc, ["-dumpmachine"], bin, token, pathPrefix: bin);
        var machine = target.Output.Trim();
        var arch = Architecture(machine);
        if (target.ExitCode != 0 || arch is null || !machine.Contains("mingw", StringComparison.OrdinalIgnoreCase))
            return null;
        var cxx = Path.Combine(bin, "g++.exe");
        var make = Path.Combine(bin, "mingw32-make.exe");
        var rc = Path.Combine(bin, "windres.exe");
        var hasMake = generators.Contains("MinGW Makefiles") && File.Exists(make);
        var buildTool = hasMake ? make : generators.Contains("Ninja") ? FindNinja(bin) : null;
        if (!File.Exists(cxx) || !File.Exists(rc) || buildTool is null)
        {
            diagnostics.Add($"{bin}：MinGW 工具不完整，需要同目录的 g++ 和 windres，以及 mingw32-make 或 Ninja。");
            return null;
        }
        var runtime = Path.GetFileName(Path.GetDirectoryName(bin))?.ToLowerInvariant() switch
        {
            "ucrt64" => "UCRT",
            "mingw32" or "mingw64" when Directory.Exists(Path.Combine(bin, "..", "..", "etc", "pacman.d")) => "MSVCRT",
            _ => "运行库未识别"
        };
        var version = await ProcessRunner.RunAsync(gcc, ["-dumpfullversion"], bin, token, pathPrefix: bin);
        if (version.ExitCode != 0 || string.IsNullOrWhiteSpace(version.Output))
            version = await ProcessRunner.RunAsync(gcc, ["-dumpversion"], bin, token, pathPrefix: bin);
        var generator = hasMake ? "MinGW Makefiles" : "Ninja";
        return new("MinGW", arch, version.Output.Trim(), Path.GetDirectoryName(bin)!, generator, runtime, bin, gcc, cxx, buildTool, rc);
    }

    private static async Task<Toolchain?> FindClangAsync(string bin, CancellationToken token, List<string> diagnostics)
    {
        var clang = Path.Combine(bin, "clang.exe");
        var cxx = Path.Combine(bin, "clang++.exe");
        if (!File.Exists(clang) || !File.Exists(cxx))
            return null;
        var target = await ProcessRunner.RunAsync(clang, ["-dumpmachine"], bin, token, pathPrefix: bin);
        var machine = target.Output.Trim();
        var arch = Architecture(machine);
        if (target.ExitCode != 0 || arch is null ||
            !(machine.Contains("mingw", StringComparison.OrdinalIgnoreCase) || machine.EndsWith("-windows-gnu", StringComparison.OrdinalIgnoreCase)))
        {
            diagnostics.Add($"{bin}：发现 Clang。当前自动绑定支持 GNU 目标的 Clang。");
            return null;
        }
        var ninja = FindNinja(bin);
        var rc = new[] { "llvm-windres.exe", "windres.exe", "llvm-rc.exe" }
            .Select(name => Path.Combine(bin, name)).FirstOrDefault(File.Exists);
        if (ninja is null || rc is null)
        {
            diagnostics.Add($"{bin}：Clang 候选需要 Ninja 和资源编译器。");
            return null;
        }
        var version = await ProcessRunner.RunAsync(clang, ["--version"], bin, token, pathPrefix: bin);
        var label = version.Output.Split('\n')[0].Trim();
        return new("Clang", arch, label, Path.GetDirectoryName(bin)!, "Ninja",
            "GNU / " + machine, bin, clang, cxx, ninja, rc);
    }

    private static string? Architecture(string machine)
    {
        var architecture = machine.Split('-')[0].ToLowerInvariant();
        return architecture switch
        {
            "x86_64" or "amd64" => "x64",
            "i686" or "i586" or "i486" or "i386" => "x86",
            "aarch64" or "arm64" => "arm64",
            _ => null
        };
    }

    private static string? FindNinja(string bin)
    {
        var local = Path.Combine(bin, "ninja.exe");
        return File.Exists(local) ? local : Find("ninja.exe");
    }
}
