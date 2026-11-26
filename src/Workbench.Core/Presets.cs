using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Workbench.Core;

public sealed record Preset(string Name, string File, JsonObject Definition, JsonObject Effective)
{
    public bool Hidden => Definition["hidden"]?.GetValue<bool>() == true;
    public bool Managed => Definition["vendor"]?[Presets.Vendor] is not null;
    public string Generator => Effective["generator"]?.GetValue<string>() ?? "";
    public string? Architecture => Presets.Value(Effective["architecture"]);
    public override string ToString() => Name;
}

public sealed record PresetOptions(string Name, string Configuration, Preset? Base, Preset? BuildBase,
    IReadOnlyDictionary<string, JsonNode?> Cache, IReadOnlyDictionary<string, JsonNode?> Environment,
    IReadOnlyList<string> Targets, int? Jobs = null);

public sealed record BuildPlan(string Source, string Binary, string CMake, Toolchain Toolchain,
    string PresetName, string Configuration, JsonObject ConfigurePreset, JsonObject BuildPreset);

public sealed class Presets
{
    internal const string Vendor = "workbench.local/CMakeWorkbench/1.0";
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private Presets(string source, IReadOnlyList<Preset> configure, IReadOnlyList<Preset> build)
    {
        Source = source;
        Configure = configure;
        Build = build;
    }

    public string Source { get; }
    public IReadOnlyList<Preset> Configure { get; }
    public IReadOnlyList<Preset> Build { get; }

    public static Presets Read(string directory)
    {
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!File.Exists(Path.Combine(source, "CMakeLists.txt")))
            throw new InvalidOperationException("所选目录中缺少 CMakeLists.txt。");
        var documents = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Load(Path.Combine(source, "CMakePresets.json"), false);
        Load(Path.Combine(source, "CMakeUserPresets.json"), false);
        return new(source, ReadKind("configurePresets"), ReadKind("buildPresets"));

        void Load(string file, bool required)
        {
            file = Path.GetFullPath(file);
            if (active.Contains(file))
                throw new InvalidOperationException($"预设 include 循环：{file}");
            if (documents.ContainsKey(file) || (!required && !File.Exists(file)))
                return;
            var root = ReadObject(file);
            active.Add(file);
            foreach (var entry in root["include"]?.AsArray() ?? [])
            {
                var value = entry!.GetValue<string>()
                    .Replace("${sourceDir}", CMakePath(source), StringComparison.Ordinal)
                    .Replace("${sourceParentDir}", CMakePath(Path.GetDirectoryName(source) ?? source), StringComparison.Ordinal)
                    .Replace("${sourceDirName}", Path.GetFileName(source), StringComparison.Ordinal)
                    .Replace("${fileDir}", CMakePath(Path.GetDirectoryName(file)!), StringComparison.Ordinal)
                    .Replace("${hostSystemName}", "Windows", StringComparison.Ordinal)
                    .Replace("${dollar}", "$", StringComparison.Ordinal);
                value = Regex.Replace(value, @"\$penv\{([^}]+)\}", m => Environment.GetEnvironmentVariable(m.Groups[1].Value) ?? "");
                if (Regex.IsMatch(value, @"\$\w*\{"))
                    throw new InvalidOperationException($"不支持的预设 include 宏：{value}");
                Load(Path.GetFullPath(value, Path.GetDirectoryName(file)!), true);
            }
            documents.Add(file, root);
            active.Remove(file);
        }

        List<Preset> ReadKind(string kind)
        {
            var nodes = new Dictionary<string, (string File, JsonObject Node)>(StringComparer.Ordinal);
            foreach (var (file, doc) in documents)
                foreach (var item in doc[kind]?.AsArray() ?? [])
                {
                    var node = item!.AsObject();
                    var name = node["name"]!.GetValue<string>();
                    if (!nodes.TryAdd(name, (file, node)))
                        throw new InvalidOperationException($"重复的 CMake 预设名称：{name}");
                }
            var expanded = new Dictionary<string, JsonObject>();
            var resolving = new HashSet<string>();
            return nodes.Select(item => new Preset(item.Key, item.Value.File, item.Value.Node, Resolve(item.Key))).ToList();

            JsonObject Resolve(string name)
            {
                if (expanded.TryGetValue(name, out var resolved))
                    return resolved;
                if (!resolving.Add(name))
                    throw new InvalidOperationException($"预设继承循环：{name}");
                if (!nodes.TryGetValue(name, out var item))
                    throw new InvalidOperationException($"找不到继承的预设：{name}");
                var result = new JsonObject();
                foreach (var parent in Strings(item.Node["inherits"]).Reverse())
                    Merge(result, Resolve(parent), true);
                Merge(result, item.Node, false);
                resolving.Remove(name);
                expanded.Add(name, result);
                return result;
            }
        }
    }

    public static IEnumerable<string> Strings(JsonNode? node) => node switch
    {
        JsonArray array => array.Select(value => value!.GetValue<string>()),
        JsonValue value => [value.GetValue<string>()],
        _ => []
    };

    public static string? Value(JsonNode? node) => node switch
    {
        JsonObject obj => Value(obj["value"]),
        JsonValue value => value.ToString(),
        _ => null
    };

    private static void Merge(JsonObject result, JsonObject values, bool inherited)
    {
        foreach (var (key, value) in values)
        {
            if (inherited && key is "name" or "hidden" or "inherits" or "description" or "displayName")
                continue;
            if (key is "environment" or "cacheVariables" or "vendor" && value is JsonObject map)
            {
                if (result[key] is not JsonObject target)
                    result[key] = target = new JsonObject();
                foreach (var (entry, content) in map)
                    target[entry] = content?.DeepClone();
            }
            else
                result[key] = value?.DeepClone();
        }
    }

    public IReadOnlyList<Toolchain> Matches(IEnumerable<Toolchain> candidates, Preset? preset)
    {
        var architecture = preset is null ? null : RequestedArchitecture(preset);
        var generator = preset?.Generator ?? "";
        var family = generator.StartsWith("Visual Studio", StringComparison.Ordinal) ? "MSVC"
            : generator is "MinGW Makefiles" ? "MinGW" : null;
        var preferNinja = Source.Any(character => character > 127);
        var originalCompiler = Value(preset?.Effective["cacheVariables"]?["CMAKE_CXX_COMPILER"])?.Replace('\\', '/');
        var requiresUcrt = originalCompiler?.Contains("/ucrt64/", StringComparison.OrdinalIgnoreCase) == true;
        return candidates.Where(toolchain => (family is null || toolchain.Family == family) &&
                (architecture is null || toolchain.Architecture == architecture) &&
                (!requiresUcrt || toolchain.Runtime == "UCRT"))
            .OrderByDescending(toolchain => preferNinja && toolchain.Family == "MinGW" && toolchain.Generator == "Ninja")
            .ThenByDescending(toolchain => toolchain.Generator == generator)
            .ThenByDescending(toolchain => originalCompiler is not null &&
                string.Equals(toolchain.Cxx?.Replace('\\', '/'), originalCompiler, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(toolchain => toolchain.Architecture == "x64")
            .ThenByDescending(toolchain => toolchain.Runtime == "UCRT" && preset is null)
            .ToList();
    }

    private static string? RequestedArchitecture(Preset preset)
    {
        var value = (preset.Architecture ?? "").ToLowerInvariant();
        if (value is "win32" or "x86")
            return "x86";
        if (value is "amd64" or "x64")
            return "x64";
        if (value == "arm64")
            return value;
        var name = preset.Name.ToLowerInvariant();
        if (Regex.IsMatch(name, @"\b(mingw32|x86)\b"))
            return "x86";
        if (Regex.IsMatch(name, @"\b(mingw64|ucrt64|x64)\b"))
            return "x64";
        if (Regex.IsMatch(name, @"\b(arm64|aarch64)\b"))
            return "arm64";
        var compiler = (Value(preset.Effective["cacheVariables"]?["CMAKE_CXX_COMPILER"]) ?? "")
            .Replace('\\', '/').ToLowerInvariant();
        if (Regex.IsMatch(compiler, @"x86_64-w64|/(mingw64|ucrt64)/"))
            return "x64";
        if (Regex.IsMatch(compiler, @"i[3-6]86-w64|/mingw32/"))
            return "x86";
        if (Regex.IsMatch(compiler, @"aarch64-w64|/clangarm64/"))
            return "arm64";
        return null;
    }

    public Preset? BuildFor(Preset? preset, string configuration) => preset is null ? null :
        Build.Where(item => !item.Hidden && !item.Managed &&
                           Value(item.Effective["configurePreset"]) == preset.Name)
             .OrderByDescending(item => Value(item.Effective["configuration"]) == configuration)
             .FirstOrDefault();

    public BuildPlan Plan(ToolchainScan scan, Toolchain toolchain, PresetOptions options)
    {
        if (!Regex.IsMatch(options.Name, @"^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$"))
            throw new InvalidOperationException("预设名称须为 1–64 位英文字母、数字、点、连字符或下划线，并以字母或数字开头。");
        if (!Matches([toolchain], options.Base).Contains(toolchain))
            throw new InvalidOperationException("所选工具链的类型或目标架构与基础预设不匹配。");
        if (options.Jobs is <= 0)
            throw new InvalidOperationException("并行数必须大于零。");
        if (string.IsNullOrWhiteSpace(options.Configuration))
            throw new InvalidOperationException("请选择构建配置。");
        if (options.Base?.Managed == true || options.BuildBase?.Managed == true)
            throw new InvalidOperationException("请选择项目原有预设作为继承来源。");

        var customToolchain = options.Cache.TryGetValue("CMAKE_TOOLCHAIN_FILE", out var optionToolchain)
            ? optionToolchain : options.Base?.Effective["toolchainFile"] ?? options.Base?.Effective["cacheVariables"]?["CMAKE_TOOLCHAIN_FILE"];
        var identity = string.Join('|', Source, scan.CMake, scan.CMakeVersion, toolchain.Root, toolchain.Version,
            toolchain.Architecture, toolchain.Generator, toolchain.C, toolchain.Cxx, toolchain.Make, toolchain.Resource,
            customToolchain, options.Base?.Effective["toolset"], options.Configuration);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12].ToLowerInvariant();
        var binary = Path.Combine(Source, "build-workbench", $"{options.Name}-{hash}");
        var configure = new JsonObject
        {
            ["name"] = options.Name,
            ["displayName"] = options.Name,
            ["generator"] = toolchain.Generator,
            ["binaryDir"] = "${sourceDir}/" + CMakePath(Path.GetRelativePath(Source, binary)),
            ["vendor"] = new JsonObject { [Vendor] = new JsonObject { ["cmakeVersion"] = scan.CMakeVersion } }
        };
        if (options.Base is not null)
            configure["inherits"] = options.Base.Name;

        var cache = new JsonObject();
        var environment = new JsonObject();
        foreach (var (name, value) in options.Cache)
            cache[name] = value?.DeepClone();
        foreach (var (name, value) in options.Environment)
            environment[name] = value?.DeepClone();
        var buildEnvironment = new JsonObject();

        if (toolchain.Family == "MSVC")
        {
            configure["architecture"] = toolchain.Architecture == "x86" ? "Win32" : toolchain.Architecture;
            cache["CMAKE_GENERATOR_INSTANCE"] = CMakePath(toolchain.Root);
            cache["CMAKE_BUILD_TYPE"] = null;
            ClearInheritedCompilerOverrides(cache, options.Base);
        }
        else
        {
            if (options.Base?.Effective["architecture"] is not null)
                configure["architecture"] = new JsonObject { ["value"] = toolchain.Architecture, ["strategy"] = "external" };
            if (options.Base?.Effective["toolset"] is { } toolset)
                configure["toolset"] = new JsonObject { ["value"] = Value(toolset), ["strategy"] = "external" };
            cache["CMAKE_GENERATOR_INSTANCE"] = null;
            cache["CMAKE_BUILD_TYPE"] = options.Configuration;
            cache["CMAKE_C_COMPILER"] = CMakePath(toolchain.C!);
            cache["CMAKE_CXX_COMPILER"] = CMakePath(toolchain.Cxx!);
            cache["CMAKE_MAKE_PROGRAM"] = CMakePath(toolchain.Make!);
            cache["CMAKE_RC_COMPILER"] = CMakePath(toolchain.Resource!);
            var pathKey = environment.Select(entry => entry.Key).FirstOrDefault(key => key.Equals("PATH", StringComparison.OrdinalIgnoreCase));
            var extraPath = pathKey is null ? null : Value(environment[pathKey]);
            if (pathKey is not null && string.IsNullOrWhiteSpace(extraPath))
                extraPath = "$penv{PATH}";
            configure["vendor"]![Vendor]!["pathOverride"] = extraPath;
            if (pathKey is not null)
                environment.Remove(pathKey);
            foreach (var preset in new[] { options.Base, options.BuildBase })
                foreach (var key in (preset?.Effective["environment"] as JsonObject ?? []).Select(entry => entry.Key))
                    if (key != "PATH" && key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
                        environment[key] = buildEnvironment[key] = null;

            var configurePath = extraPath ?? WithoutCompilerDirectory(EnvironmentPath(options.Base?.Effective), options.Base);
            var buildPath = extraPath ?? WithoutCompilerDirectory(EnvironmentPath(options.BuildBase?.Effective), options.Base)
                ?? configurePath;
            environment["PATH"] = WithCompilerDirectory(toolchain.Bin!, configurePath);
            buildEnvironment["PATH"] = WithCompilerDirectory(toolchain.Bin!, buildPath);
        }
        if (environment.Count > 0)
            configure["environment"] = environment;
        if (cache.Count > 0)
            configure["cacheVariables"] = cache;

        var baseGenerator = options.Base?.Generator;
        var detachNativeOptions = options.BuildBase?.Effective["nativeToolOptions"] is JsonArray { Count: > 0 } &&
            !string.IsNullOrEmpty(baseGenerator) && baseGenerator != toolchain.Generator &&
            !(baseGenerator.StartsWith("Visual Studio ", StringComparison.Ordinal) && toolchain.Family == "MSVC");
        var build = detachNativeOptions ? (JsonObject)options.BuildBase!.Effective.DeepClone() : new JsonObject();
        if (detachNativeOptions)
        {
            foreach (var key in new[] { "inherits", "hidden", "displayName", "description", "nativeToolOptions", "resolvePackageReferences" })
                build.Remove(key);
        }
        else if (options.BuildBase is not null)
            build["inherits"] = options.BuildBase.Name;
        build["name"] = options.Name;
        build["configurePreset"] = options.Name;
        if (build["vendor"] is not JsonObject buildVendor)
            build["vendor"] = buildVendor = new JsonObject();
        var buildMetadata = new JsonObject();
        buildVendor[Vendor] = buildMetadata;
        if (detachNativeOptions)
            buildMetadata["buildBase"] = options.BuildBase!.Name;
        if (toolchain.Family == "MSVC")
            build["configuration"] = options.Configuration;
        else if (options.BuildBase?.Effective["configuration"] is not null)
            build["configuration"] = options.Configuration;
        if (options.Targets.Count > 0)
        {
            var targets = new JsonArray(options.Targets.Select(target => (JsonNode?)JsonValue.Create(target)).ToArray());
            build["targets"] = targets;
            if (detachNativeOptions)
                buildMetadata["targets"] = targets.DeepClone();
        }
        if (options.Jobs is { } jobs)
        {
            build["jobs"] = jobs;
            if (detachNativeOptions)
                buildMetadata["jobs"] = jobs;
        }
        if (buildEnvironment.Count > 0)
        {
            if (build["environment"] is not JsonObject values)
                build["environment"] = values = new JsonObject();
            foreach (var (name, value) in buildEnvironment)
                values[name] = value?.DeepClone();
        }

        return new(Source, binary, scan.CMake, toolchain, options.Name, options.Configuration, configure, build);
    }

    public BuildPlan LoadPlan(ToolchainScan scan, string name)
    {
        var configure = Configure.SingleOrDefault(preset => preset.Managed && preset.Name == name)
            ?? throw new InvalidOperationException($"找不到工作台预设 {name}。请先运行 configure。");
        var build = Build.SingleOrDefault(preset => preset.Managed && preset.Name == name)
            ?? throw new InvalidOperationException($"找不到构建预设 {name}。");
        var cache = configure.Effective["cacheVariables"];
        var vs = Value(cache?["CMAKE_GENERATOR_INSTANCE"]);
        var candidate = scan.Candidates.FirstOrDefault(toolchain => toolchain.Generator == configure.Generator &&
            (vs is not null ? SamePath(vs, toolchain.Root) && RequestedArchitecture(configure) == toolchain.Architecture
                            : MatchesPath("CMAKE_C_COMPILER", toolchain.C) &&
                              MatchesPath("CMAKE_CXX_COMPILER", toolchain.Cxx) &&
                              MatchesPath("CMAKE_MAKE_PROGRAM", toolchain.Make) &&
                              MatchesPath("CMAKE_RC_COMPILER", toolchain.Resource)));
        if (candidate is null)
            throw new InvalidOperationException("此本机预设所绑定的工具链已不可用。请重新扫描并配置。");
        if (!string.Equals(Value(configure.Definition["vendor"]?[Vendor]?["cmakeVersion"]), scan.CMakeVersion, StringComparison.Ordinal) ||
            !string.Equals(Value(configure.Definition["vendor"]?[Vendor]?["toolchainVersion"]), candidate.Version, StringComparison.Ordinal))
            throw new InvalidOperationException("CMake 或工具链版本已变化。请重新配置并生成新的构建目录。");

        var binary = Value(configure.Effective["binaryDir"])!.Replace("${sourceDir}", Source, StringComparison.Ordinal);
        var configuration = Value(build.Effective["configuration"]) ?? Value(cache?["CMAKE_BUILD_TYPE"]) ?? "Debug";
        return new(Source, Path.GetFullPath(binary, Source), scan.CMake, candidate, name, configuration,
            configure.Definition, build.Definition);

        bool MatchesPath(string key, string? path) =>
            path is not null && Value(cache?[key]) is { } saved && SamePath(saved, path);
    }

    public static string? BuildParent(Preset? preset) => Strings(preset?.Definition["inherits"]).FirstOrDefault()
        ?? Value(preset?.Definition["vendor"]?[Vendor]?["buildBase"]);

    internal static JsonNode? LocalBuildOverride(Preset? preset, string key)
    {
        var metadata = preset?.Definition["vendor"]?[Vendor];
        return metadata?["buildBase"] is null ? preset?.Definition[key] : metadata[key];
    }

    public static string? LocalPathOverride(Preset preset)
    {
        if (preset.Definition["vendor"]?[Vendor] is JsonObject metadata && metadata.ContainsKey("pathOverride"))
            return Value(metadata["pathOverride"]);
        var path = WithoutCompilerDirectory(EnvironmentPath(preset.Definition), preset);
        return path == "$penv{PATH}" ? null : path;
    }

    private static string? EnvironmentPath(JsonObject? preset) =>
        (preset?["environment"] as JsonObject ?? []).Where(entry => entry.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase))
            .Select(entry => Value(entry.Value)).FirstOrDefault(value => value is not null);

    private static string? WithoutCompilerDirectory(string? path, Preset? preset)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var cache = preset?.Effective["cacheVariables"];
        var compilerDirectories = new[] { "CMAKE_CXX_COMPILER", "CMAKE_C_COMPILER" }
            .Select(key => Value(cache?[key])).OfType<string>()
            .Select(value => Path.GetDirectoryName(value)).OfType<string>()
            .Where(directory => directory.Length > 0)
            .Select(directory => CMakePath(directory).TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entries = path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(entry => !compilerDirectories.Contains(CMakePath(entry.Trim('"')).TrimEnd('/')));
        var remaining = string.Join(';', entries);
        return remaining.Length == 0 ? null : remaining;
    }

    private static string WithCompilerDirectory(string directory, string? path)
    {
        var prefix = CMakePath(directory);
        var entries = (path ?? "$penv{PATH}").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(entry => !string.Equals(CMakePath(entry.Trim('"')).TrimEnd('/'), prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        return string.Join(';', entries.Prepend(prefix));
    }

    public static void Save(BuildPlan plan)
    {
        using var lease = AcquireProjectLock(plan.Source);
        SaveLocked(plan);
    }

    internal static FileStream AcquireProjectLock(string source)
    {
        var root = Path.Combine(source, "build-workbench");
        Directory.CreateDirectory(root);
        try { return File.Open(Path.Combine(root, ".workbench.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
        catch (IOException error)
        {
            throw new InvalidOperationException("无法锁定项目构建目录。请确认另一个 Workbench 实例已完成当前操作。", error);
        }
    }

    internal static void SaveLocked(BuildPlan plan) => SaveLocked(plan.Source, [plan]);

    internal static void SaveLocked(string source, IReadOnlyList<BuildPlan> plans)
    {
        var userFile = Path.Combine(source, "CMakeUserPresets.json");
        var project = Read(source);
        var root = File.Exists(userFile) ? ReadObject(userFile) : new JsonObject { ["version"] = 3 };
        root["version"] = Math.Max(3, root["version"]!.GetValue<int>());
        foreach (var plan in plans)
        {
            WritePreset("configurePresets", project.Configure, plan.ConfigurePreset, plan);
            WritePreset("buildPresets", project.Build, plan.BuildPreset, plan);
        }
        var content = root.ToJsonString(Indented) + Environment.NewLine;
        if (File.Exists(userFile) && File.ReadAllText(userFile) == content)
            return;
        var temp = userFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content);
            File.Move(temp, userFile, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }

        void WritePreset(string kind, IReadOnlyList<Preset> existing, JsonObject replacement, BuildPlan plan)
        {
            var match = existing.FirstOrDefault(preset => preset.Name == plan.PresetName);
            if (match is not null && (!match.Managed || !SamePath(match.File, userFile)))
                throw new InvalidOperationException($"名称 {plan.PresetName} 已被现有预设使用。请选择其他名称。");
            if (root[kind] is not JsonArray array)
                root[kind] = array = new JsonArray();
            var updated = (JsonObject)replacement.DeepClone();
            updated["vendor"]![Vendor]!["toolchainVersion"] = plan.Toolchain.Version;
            if (match is null)
                array.Add(updated);
            else
            {
                var index = array.Select((node, index) => (node, index))
                    .First(entry => Value(entry.node?["name"]) == plan.PresetName).index;
                array[index] = updated;
            }
        }
    }

    private static void ClearInheritedCompilerOverrides(JsonObject cache, Preset? preset)
    {
        foreach (var key in new[] { "CMAKE_C_COMPILER", "CMAKE_CXX_COMPILER", "CMAKE_MAKE_PROGRAM", "CMAKE_RC_COMPILER" })
            if (preset?.Effective["cacheVariables"]?[key] is not null || cache.ContainsKey(key))
                cache[key] = null;
    }

    private static bool SamePath(string first, string second) =>
        string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

    private static JsonObject ReadObject(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject
                ?? throw new InvalidOperationException($"预设文件的根节点必须是 JSON 对象：{path}");
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException($"预设文件不是有效的 JSON：{path}{Environment.NewLine}{error.Message}", error);
        }
    }

    private static string CMakePath(string path) => path.Replace('\\', '/');
}
