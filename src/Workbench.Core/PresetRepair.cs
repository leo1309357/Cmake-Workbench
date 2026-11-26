using System.Text.Json.Nodes;

namespace Workbench.Core;

public static class PresetRepair
{
    public static async Task<IReadOnlyList<BuildPlan>> RepairAsync(string source, ToolchainScan scan,
        Toolchain? preferred, CancellationToken token, Action<string>? log = null)
    {
        using var lease = Presets.AcquireProjectLock(source);
        var project = Presets.Read(source);
        var bases = project.Configure.Where(IsNativePreset).ToArray();
        if (bases.Length == 0)
            return [];
        var listing = await ProcessRunner.RunAsync(scan.CMake, ["--list-presets=configure"], project.Source, token);
        if (listing.ExitCode != 0)
            throw new InvalidOperationException("CMake 无法读取项目预设：" + listing.Error.Trim());
        var enabled = listing.Output.Split('\n').Select(line => line.Trim())
            .Where(line => line.StartsWith('"') && line.IndexOf('"', 1) > 0)
            .Select(line => line[1..line.IndexOf('"', 1)]).ToHashSet(StringComparer.Ordinal);
        var plans = new List<BuildPlan>();
        var verification = new Dictionary<Toolchain, bool>();
        var localFile = Path.Combine(project.Source, "CMakeUserPresets.json");
        foreach (var basis in bases)
        {
            token.ThrowIfCancellationRequested();
            if (!enabled.Contains(basis.Name))
            {
                log?.Invoke($"跳过 {basis.Name}，CMake 在当前环境中未启用此预设。");
                continue;
            }
            var matches = project.Matches(scan.Candidates, basis);
            if (matches.Count == 0)
            {
                log?.Invoke($"跳过 {basis.Name}，没有匹配的工具链。");
                continue;
            }

            var candidates = preferred is not null && matches.Contains(preferred)
                ? new[] { preferred }.Concat(matches.Where(candidate => candidate != preferred))
                : matches;
            Toolchain? selected = null;
            foreach (var candidate in candidates)
            {
                if (!verification.TryGetValue(candidate, out var passed))
                    verification[candidate] = passed = await VerifyAsync(scan, candidate, token, log);
                if (passed)
                {
                    selected = candidate;
                    break;
                }
            }
            if (selected is null)
            {
                log?.Invoke($"跳过 {basis.Name}，匹配的工具链均未通过编译验证。");
                continue;
            }
            var standardName = "workbench-" + basis.Name;
            var existingNames = project.Configure.Where(preset => IsLocal(preset) && preset.Managed &&
                    Presets.Strings(preset.Definition["inherits"]).FirstOrDefault() == basis.Name)
                .Select(preset => preset.Name);
            foreach (var name in existingNames.Prepend(standardName).Distinct())
            {
                if (name.Length > 64 || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                {
                    log?.Invoke($"跳过 {name}，请在预设编辑器中为它指定本机预设名称。");
                    continue;
                }
                var oldConfigure = project.Configure.FirstOrDefault(preset => preset.Name == name);
                var oldBuild = project.Build.FirstOrDefault(preset => preset.Name == name);
                if (new[] { oldConfigure, oldBuild }.OfType<Preset>().Any(preset => !preset.Managed || !IsLocal(preset)) ||
                    oldConfigure is not null && Presets.Strings(oldConfigure.Definition["inherits"]).FirstOrDefault() != basis.Name)
                {
                    log?.Invoke($"跳过 {name}，该预设名称已占用。");
                    continue;
                }
                var plan = Rebind(project, scan, selected, basis, name, oldConfigure, oldBuild);
                if (name == standardName)
                    plan.ConfigurePreset["displayName"] = $"{basis.Name}（Workbench 本机）";
                plans.Add(plan);
            }
        }

        token.ThrowIfCancellationRequested();
        if (plans.Count > 0)
        {
            Presets.SaveLocked(project.Source, plans);
            foreach (var plan in plans)
                log?.Invoke($"{plan.PresetName} · {plan.Toolchain.Label}");
        }
        return plans;

        bool IsLocal(Preset preset) => string.Equals(preset.File, localFile, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task CheckVisualStudioAsync(IReadOnlyList<BuildPlan> plans,
        CancellationToken token, Action<string> log)
    {
        if (plans.Count == 0)
            return;
        var cmake = await Toolchains.FindVisualStudioCMakeAsync(token);
        if (cmake is null)
        {
            log("未找到 Visual Studio 自带的 CMake。预设已保存，IDE 兼容性待验证。");
            return;
        }

        var source = plans[0].Source;
        var presets = await ProcessRunner.RunAsync(cmake, ["--list-presets=all"], source, token);
        if (presets.ExitCode != 0)
        {
            log($"Visual Studio 自带的 CMake 无法读取预设：{presets.Error.Trim()}");
            return;
        }
        log($"Visual Studio 自带的 CMake 已成功读取预设 · {cmake}");

        var capabilities = await ProcessRunner.RunAsync(cmake, ["-E", "capabilities"], source, token);
        if (capabilities.ExitCode != 0)
        {
            log("未能检查 Visual Studio 自带 CMake 支持的生成器。");
            return;
        }
        var supported = JsonNode.Parse(capabilities.Output)!["generators"]!.AsArray()
            .Select(generator => Presets.Value(generator?["name"])).ToHashSet(StringComparer.Ordinal);
        var unsupported = plans.Select(plan => plan.Toolchain.Generator).Distinct()
            .Where(generator => !supported.Contains(generator)).ToArray();
        if (unsupported.Length > 0)
            log("Visual Studio 自带的 CMake 缺少生成器：" + string.Join(", ", unsupported));
    }

    private static BuildPlan Rebind(Presets project, ToolchainScan scan, Toolchain toolchain,
        Preset basis, string name, Preset? oldConfigure, Preset? oldBuild)
    {
        var configuration = Presets.Value(oldBuild?.Effective["configuration"])
            ?? Presets.Value(oldConfigure?.Effective["cacheVariables"]?["CMAKE_BUILD_TYPE"])
            ?? Presets.Value(basis.Effective["cacheVariables"]?["CMAKE_BUILD_TYPE"])
            ?? Presets.Value(project.BuildFor(basis, "Debug")?.Effective["configuration"]) ?? "Debug";
        var cache = ReadOverrides(oldConfigure, "cacheVariables");
        var environment = ReadOverrides(oldConfigure, "environment");
        foreach (var key in new[] { "CMAKE_C_COMPILER", "CMAKE_CXX_COMPILER", "CMAKE_MAKE_PROGRAM",
            "CMAKE_RC_COMPILER", "CMAKE_GENERATOR_INSTANCE", "CMAKE_BUILD_TYPE" })
            cache.Remove(key);
        if (toolchain.Bin is not null)
        {
            foreach (var key in environment.Keys.Where(key => key.Equals("PATH", StringComparison.OrdinalIgnoreCase)).ToArray())
                environment.Remove(key);
            if (oldConfigure is not null && Presets.LocalPathOverride(oldConfigure) is { } path)
                environment["PATH"] = path;
            cache.TryAdd("CMAKE_EXPORT_COMPILE_COMMANDS", true);
        }
        var jobs = Presets.LocalBuildOverride(oldBuild, "jobs")?.GetValue<int>();
        var targets = Presets.Strings(Presets.LocalBuildOverride(oldBuild, "targets")).ToArray();
        var buildBase = oldBuild is null ? project.BuildFor(basis, configuration) :
            project.Build.FirstOrDefault(preset => Presets.BuildParent(oldBuild) == preset.Name);
        return project.Plan(scan, toolchain, new(name, configuration, basis, buildBase, cache, environment, targets, jobs));
    }

    private static bool IsNativePreset(Preset preset) => !preset.Hidden && !preset.Managed &&
        (preset.Generator == "MinGW Makefiles" || preset.Generator.StartsWith("Visual Studio ", StringComparison.Ordinal)) &&
        Presets.Value(preset.Effective["toolchainFile"]) is null &&
        Presets.Value(preset.Effective["cacheVariables"]?["CMAKE_TOOLCHAIN_FILE"]) is null;

    private static Dictionary<string, JsonNode?> ReadOverrides(Preset? preset, string field) =>
        (preset?.Definition[field] as JsonObject ?? []).ToDictionary(entry => entry.Key, entry => entry.Value);

    private static async Task<bool> VerifyAsync(ToolchainScan scan, Toolchain candidate, CancellationToken token, Action<string>? log)
    {
        log?.Invoke($"验证 {candidate.Label}");
        try
        {
            await WorkbenchProject.VerifyAsync(scan.CMake, candidate, token);
            return true;
        }
        catch (InvalidOperationException error)
        {
            log?.Invoke(error.Message);
            return false;
        }
    }
}
