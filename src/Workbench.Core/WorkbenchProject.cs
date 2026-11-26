using System.Text.Json.Nodes;

namespace Workbench.Core;

public sealed record BuildTarget(string Name, string Configuration, string Path)
{
    public string Label => $"{Name} · {Configuration}";
}

public static class WorkbenchProject
{
    public static async Task<string> GitStatusAsync(string source, CancellationToken token)
    {
        var git = Toolchains.Find("git.exe");
        if (git is null)
            return "未找到 Git。";
        var result = await ProcessRunner.RunAsync(git,
            ["--no-optional-locks", "-c", "core.quotepath=false", "status", "--short", "--branch",
             "--ahead-behind", "--untracked-files=normal"], source, token);
        return result.ExitCode == 0 ? result.Output.TrimEnd() : result.Error.Trim();
    }

    public static async Task VerifyAsync(string cmake, Toolchain toolchain, CancellationToken token, Action<string>? log = null)
    {
        var probe = Directory.CreateTempSubdirectory("cmake-workbench-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(probe.FullName, "CMakeLists.txt"), """
                cmake_minimum_required(VERSION 3.25)
                project(WorkbenchProbe LANGUAGES C CXX RC)
                add_executable(workbench_probe main.cpp platform.c probe.rc)
                target_compile_features(workbench_probe PRIVATE cxx_std_17)
                """, token);
            await File.WriteAllTextAsync(Path.Combine(probe.FullName, "main.cpp"),
                "#include <string_view>\nint main() { return std::string_view{\"Windows\"}.empty(); }\n", token);
            await File.WriteAllTextAsync(Path.Combine(probe.FullName, "platform.c"),
                "#include <windows.h>\nint platform_probe(void) { return GetCurrentProcessId() != 0; }\n", token);
            await File.WriteAllTextAsync(Path.Combine(probe.FullName, "probe.rc"),
                "#include <windows.h>\n1 RCDATA { 42 }\n", token);

            var binary = Path.Combine(probe.FullName, "build");
            var args = new List<string> { "-S", probe.FullName, "-B", binary, "-G", toolchain.Generator };
            if (toolchain.Family == "MSVC")
            {
                args.AddRange(["-A", toolchain.Architecture == "x86" ? "Win32" : toolchain.Architecture,
                    "-DCMAKE_GENERATOR_INSTANCE=" + toolchain.Root.Replace('\\', '/')]);
            }
            else
            {
                args.AddRange(["-DCMAKE_C_COMPILER=" + toolchain.C!.Replace('\\', '/'),
                    "-DCMAKE_CXX_COMPILER=" + toolchain.Cxx!.Replace('\\', '/'),
                    "-DCMAKE_MAKE_PROGRAM=" + toolchain.Make!.Replace('\\', '/'),
                    "-DCMAKE_RC_COMPILER=" + toolchain.Resource!.Replace('\\', '/')]);
            }
            await ExecuteAsync("工具链配置", cmake, args, probe.FullName, token, log, toolchain.Bin);
            await ExecuteAsync("工具链编译与链接", cmake, ["--build", binary, "--config", "Debug"],
                probe.FullName, token, log, toolchain.Bin);
        }
        finally
        {
            try { probe.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static async Task<IReadOnlyList<BuildTarget>> ConfigureAsync(BuildPlan plan, CancellationToken token,
        Action<string>? log = null, bool verify = true)
    {
        if (verify)
            await VerifyAsync(plan.CMake, plan.Toolchain, token, log);
        token.ThrowIfCancellationRequested();
        using var lease = Presets.AcquireProjectLock(plan.Source);
        Presets.SaveLocked(plan);
        var query = Path.Combine(plan.Binary, ".cmake", "api", "v1", "query", "client-workbench");
        Directory.CreateDirectory(query);
        var marker = ConfiguredMarker(plan);
        File.Delete(marker);
        foreach (var name in new[] { "codemodel-v2", "cache-v2", "toolchains-v1" })
            File.WriteAllText(Path.Combine(query, name), "");
        await ExecuteAsync("项目配置", plan.CMake, ["--preset", plan.PresetName], plan.Source, token, log);
        await File.WriteAllTextAsync(marker, ConfigurationDefinition(plan).ToJsonString(), token);
        return ReadTargets(plan);
    }

    public static async Task BuildAsync(BuildPlan plan, CancellationToken token, Action<string>? log = null)
    {
        using var lease = Presets.AcquireProjectLock(plan.Source);
        EnsureConfigured(plan);
        await ExecuteAsync("项目构建", plan.CMake, ["--build", "--preset", plan.PresetName],
            plan.Source, token, log);
    }

    public static Task RunAsync(BuildPlan plan, BuildTarget target, IEnumerable<string> arguments, string? workingDirectory,
        CancellationToken token, Action<string>? log = null)
    {
        if (!ReadTargets(plan).Contains(target))
            throw new InvalidOperationException("所选程序不属于当前构建预设。请重新选择本预设的可执行目标。");
        if (!File.Exists(target.Path))
            throw new InvalidOperationException($"尚未生成目标 {target.Label}，请先构建。");
        var cwd = string.IsNullOrWhiteSpace(workingDirectory) ? Path.GetDirectoryName(target.Path)!
            : Path.GetFullPath(workingDirectory, plan.Source);
        if (!Directory.Exists(cwd))
            throw new DirectoryNotFoundException(cwd);
        return ExecuteAsync("运行目标", target.Path, arguments, cwd, token, log, plan.Toolchain.Bin, false);
    }

    public static IReadOnlyList<BuildTarget> ReadTargets(BuildPlan plan)
    {
        EnsureConfigured(plan);
        var reply = Path.Combine(plan.Binary, ".cmake", "api", "v1", "reply");
        if (!Directory.Exists(reply))
            return [];
        var file = Directory.EnumerateFiles(reply, "index-*.json").OrderDescending(StringComparer.Ordinal).FirstOrDefault();
        if (file is null)
            return [];
        var index = Read(file);
        var reference = index["reply"]?["client-workbench"]?["codemodel-v2"]?["jsonFile"]
            ?? (index["objects"] as JsonArray)?.FirstOrDefault(item =>
                Presets.Value(item?["kind"]) == "codemodel" && Presets.Value(item?["version"]?["major"]) == "2")?["jsonFile"];
        if (reference is null)
            return [];
        var model = Read(Path.Combine(reply, reference.GetValue<string>()));
        var result = new List<BuildTarget>();
        foreach (var config in model["configurations"]!.AsArray())
        {
            var configuration = config!["name"]!.GetValue<string>();
            if (configuration.Length > 0 && !string.Equals(configuration, plan.Configuration, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var item in config["targets"]?.AsArray() ?? [])
            {
                var target = Read(Path.Combine(reply, item!["jsonFile"]!.GetValue<string>()));
                if (Presets.Value(target["type"]) != "EXECUTABLE")
                    continue;
                var artifact = target["artifacts"]?.AsArray()
                    .Select(artifact => Presets.Value(artifact?["path"]))
                    .FirstOrDefault(path => path?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true);
                if (artifact is not null)
                    result.Add(new(item["name"]!.GetValue<string>(), configuration, Path.GetFullPath(artifact, plan.Binary)));
            }
        }
        return result.OrderBy(target => target.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static void EnsureConfigured(BuildPlan plan)
    {
        var cacheFile = Path.Combine(plan.Binary, "CMakeCache.txt");
        if (!File.Exists(cacheFile))
            throw new InvalidOperationException("此目录还没有成功配置，请先配置项目。");
        var cache = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(cacheFile))
        {
            if (!line.StartsWith("CMAKE_", StringComparison.Ordinal))
                continue;
            var colon = line.IndexOf(':');
            var separator = line.IndexOf('=');
            if (colon > 0 && separator > colon)
                cache[line[..colon]] = line[(separator + 1)..];
        }
        if (!MatchesPath("CMAKE_HOME_DIRECTORY", plan.Source) || !MatchesPath("CMAKE_CACHEFILE_DIR", plan.Binary))
            throw new InvalidOperationException("构建缓存来自其他项目路径或构建目录。请重新配置以创建本机的构建目录。");

        var toolchain = plan.Toolchain;
        var matchesToolchain = toolchain.Family == "MSVC"
            ? MatchesPath("CMAKE_GENERATOR_INSTANCE", toolchain.Root) &&
              cache.GetValueOrDefault("CMAKE_GENERATOR_PLATFORM") == (toolchain.Architecture == "x86" ? "Win32" : toolchain.Architecture)
            : MatchesPath("CMAKE_CXX_COMPILER", toolchain.Cxx!) && MatchesPath("CMAKE_C_COMPILER", toolchain.C!) &&
              MatchesPath("CMAKE_RC_COMPILER", toolchain.Resource!) && MatchesPath("CMAKE_MAKE_PROGRAM", toolchain.Make!) &&
              string.Equals(cache.GetValueOrDefault("CMAKE_BUILD_TYPE"), plan.Configuration, StringComparison.OrdinalIgnoreCase);
        if (cache.GetValueOrDefault("CMAKE_GENERATOR") != toolchain.Generator || !matchesToolchain)
            throw new InvalidOperationException("构建缓存中的工具链或配置与当前预设不一致。请重新配置项目。");

        var marker = ConfiguredMarker(plan);
        if (File.Exists(marker))
        {
            try
            {
                if (Read(marker) is JsonObject previous &&
                    JsonNode.DeepEquals(WithoutPresetLabels(previous), ConfigurationDefinition(plan)))
                    return;
            }
            catch (System.Text.Json.JsonException) { }
        }
        throw new InvalidOperationException("此预设需要重新配置。请先配置项目，再构建或运行。");

        bool MatchesPath(string key, string path) => cache.TryGetValue(key, out var value) &&
            Path.IsPathFullyQualified(value) &&
            string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), StringComparison.OrdinalIgnoreCase);
    }

    private static string ConfiguredMarker(BuildPlan plan) => Path.Combine(plan.Binary, ".workbench-configured.json");

    private static JsonObject ConfigurationDefinition(BuildPlan plan)
    {
        var preset = Presets.Read(plan.Source).Configure.SingleOrDefault(item => item.Name == plan.PresetName && item.Managed)
            ?? throw new InvalidOperationException($"找不到工作台预设 {plan.PresetName}。");
        return WithoutPresetLabels((JsonObject)preset.Effective.DeepClone());
    }

    private static JsonObject WithoutPresetLabels(JsonObject definition)
    {
        definition.Remove("vendor");
        definition.Remove("displayName");
        definition.Remove("description");
        return definition;
    }

    private static JsonNode Read(string path) => JsonNode.Parse(File.ReadAllText(path))!;

    private static async Task ExecuteAsync(string stage, string executable, IEnumerable<string> args,
        string cwd, CancellationToken token, Action<string>? log, string? pathPrefix = null, bool cleanBuildEnvironment = true)
    {
        var arguments = args.ToArray();
        log?.Invoke($"[{stage}] {executable} {string.Join(' ', arguments.Select(arg => arg.Contains(' ') ? $"\"{arg}\"" : arg))}");
        var result = await ProcessRunner.RunAsync(executable, arguments, cwd, token, log, pathPrefix, cleanBuildEnvironment,
            captureLimit: 65536);
        if (result.ExitCode != 0)
        {
            var detail = string.Join(Environment.NewLine, (result.Error.Length > 0 ? result.Error : result.Output)
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).TakeLast(14));
            throw new InvalidOperationException($"{stage}失败（退出码 {result.ExitCode}）。{Environment.NewLine}{detail}");
        }
    }
}
