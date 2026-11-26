using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Workbench.Core;

namespace Workbench.Desktop;

public sealed record PresetChoice(string Label, Preset? Preset);
public sealed record ParameterPreview(string Field, string Value, string Origin);

public enum OperationStatus { Ready, Working, Succeeded, Failed }

public partial class ParameterRow : ObservableObject
{
    [ObservableProperty] private string name = "";
    [ObservableProperty] private string type = "STRING";
    [ObservableProperty] private string value = "";
}

public partial class WorkbenchViewModel : ObservableObject
{
    private const int LogLineLimit = 4000;
    private Presets? project;
    private ToolchainScan? scan;
    private BuildPlan? configuredDraft;
    private CancellationTokenSource? operation;
    private readonly Queue<string> pendingLog = new();
    private readonly ObservableCollection<string> logLines = new();
    private readonly System.Windows.Threading.DispatcherTimer logTimer;

    public WorkbenchViewModel()
    {
        logTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        logTimer.Tick += (_, _) => FlushLog();
        logTimer.Start();
        ProjectDirectory = InitialDirectory();
    }

    public ReadOnlyObservableCollection<string> LogLines => field ??= new(logLines);
    public ObservableCollection<ParameterRow> CacheVariables { get; } = new();
    public ObservableCollection<ParameterRow> EnvironmentVariables { get; } = new();
    private static readonly string[] CacheTypes = ["STRING", "BOOL", "PATH", "FILEPATH", "INTERNAL", "UNSET"];
    public string[] Configurations { get; } = ["Debug", "Release", "RelWithDebInfo", "MinSizeRel"];

    [ObservableProperty] private string projectDirectory = "";
    [ObservableProperty] private string projectTitle = "选择项目目录";
    [ObservableProperty] private string cmakeLabel = "尚未扫描";
    [ObservableProperty] private string gitStatus = "尚未打开项目。";
    [ObservableProperty] private string status = "就绪";
    [ObservableProperty] private OperationStatus statusKind;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool canCancel;
    [ObservableProperty] private string importDirectory = "";
    [ObservableProperty] private bool deepScan;
    [ObservableProperty] private string cmakePath = "";
    [ObservableProperty] private IReadOnlyList<Toolchain> candidates = [];
    [ObservableProperty] private IReadOnlyList<Toolchain> matches = [];
    [ObservableProperty] private Toolchain? selectedTool;
    [ObservableProperty] private Toolchain? inspectedTool;
    [ObservableProperty] private IReadOnlyList<PresetChoice> baseChoices = [];
    [ObservableProperty] private PresetChoice? selectedBase;
    [ObservableProperty] private IReadOnlyList<PresetChoice> buildChoices = [];
    [ObservableProperty] private PresetChoice? selectedBuildBase;
    [ObservableProperty] private IReadOnlyList<Preset> availablePresets = [];
    [ObservableProperty] private IReadOnlyList<Preset> availableBuildPresets = [];
    [ObservableProperty] private Preset? selectedSaved;
    [ObservableProperty] private IReadOnlyList<ParameterPreview> inheritedParameters = [];
    [ObservableProperty] private string presetName = "workbench-local";
    [ObservableProperty] private string configuration = "Debug";
    [ObservableProperty] private string buildTargets = "";
    [ObservableProperty] private string jobs = "";
    [ObservableProperty] private string binaryDirectory = "尚未配置";
    [ObservableProperty] private IReadOnlyList<BuildTarget> artifacts = [];
    [ObservableProperty] private BuildTarget? selectedArtifact;
    [ObservableProperty] private string runArguments = "";
    [ObservableProperty] private string runDirectory = "";

    public bool IsIdle => !IsBusy;

    partial void OnIsBusyChanged(bool value) => OnPropertyChanged(nameof(IsIdle));

    partial void OnSelectedBaseChanged(PresetChoice? value)
    {
        var preset = value?.Preset;
        if (preset is not null)
        {
            var recommendedBuild = project?.BuildFor(preset, "Debug");
            Configuration = Presets.Value(preset.Effective["cacheVariables"]?["CMAKE_BUILD_TYPE"])
                ?? Presets.Value(recommendedBuild?.Effective["configuration"]) ?? "Debug";
        }
        RefreshBuildChoices(preset);
        RefreshMatches();
    }

    partial void OnSelectedBuildBaseChanged(PresetChoice? value)
    {
        var preset = value?.Preset;
        InheritedParameters = Preview(SelectedBase?.Preset, preset);
        BuildTargets = string.Join(", ", Presets.Strings(preset?.Effective["targets"]));
        Jobs = Presets.Value(preset?.Effective["jobs"]) ?? "";
    }

    private void RefreshBuildChoices(Preset? preset)
    {
        var children = project?.Build.Where(build => !build.Managed &&
            (preset is null || Presets.Value(build.Effective["configurePreset"]) == preset.Name))
            .Select(build => new PresetChoice(build.Name, build)) ?? [];
        BuildChoices = [new("不继承构建预设", null), .. children];
        var buildBase = project?.BuildFor(preset, Configuration);
        SelectedBuildBase = BuildChoices.FirstOrDefault(choice => choice.Preset == buildBase) ?? BuildChoices[0];
        InheritedParameters = Preview(preset, SelectedBuildBase?.Preset);
    }

    [RelayCommand]
    private async Task OpenAsync()
    {
        await PerformAsync("读取项目", async token =>
        {
            var opened = Presets.Read(ProjectDirectory);
            if (project?.Source != opened.Source)
            {
                ResetBuild();
                CacheVariables.Clear();
                EnvironmentVariables.Clear();
                PresetName = "workbench-local";
                Configuration = "Debug";
                RunDirectory = "";
                RunArguments = "";
            }
            project = opened;
            ProjectDirectory = opened.Source;
            var title = Path.GetFileName(opened.Source);
            ProjectTitle = string.IsNullOrEmpty(title) ? opened.Source : title;
            var previousBase = SelectedBase?.Preset?.Name;
            RefreshPresetLists();
            GitStatus = await WorkbenchProject.GitStatusAsync(opened.Source, token);
            await ScanCoreAsync(false, token);
            SelectedBase = BaseChoices.FirstOrDefault(choice => previousBase is not null && choice.Preset?.Name == previousBase)
                ?? BaseChoices.Skip(1)
                    .OrderByDescending(choice => choice.Preset!.Name.Contains("debug", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault(choice => opened.Matches(Candidates, choice.Preset).Count > 0)
                ?? BaseChoices[0];
            RefreshMatches();
        });
    }

    [RelayCommand]
    private async Task BrowseProjectAsync()
    {
        if (IsBusy)
            return;
        if (ChooseDirectory(ProjectDirectory) is { } selected)
        {
            ProjectDirectory = selected;
            await OpenAsync();
        }
    }

    [RelayCommand]
    private void BrowseImport()
    {
        if (!IsBusy && ChooseDirectory(ImportDirectory) is { } selected)
            ImportDirectory = selected;
    }

    [RelayCommand]
    private Task ScanAsync() => PerformAsync("扫描工具链", token => ScanCoreAsync(DeepScan, token));

    private async Task ScanCoreAsync(bool deep, CancellationToken token)
    {
        scan = await Task.Run(() => Toolchains.ScanAsync(
            string.IsNullOrWhiteSpace(ImportDirectory) ? null : ImportDirectory.Trim(),
            deep, token, string.IsNullOrWhiteSpace(CmakePath) ? null : CmakePath.Trim()), token);
        CmakeLabel = $"CMake {scan.CMakeVersion} · {scan.Candidates.Count} 个工具链候选";
        Candidates = scan.Candidates;
        InspectedTool = Candidates.FirstOrDefault();
        RefreshMatches();
        foreach (var diagnostic in scan.Diagnostics)
            Log(diagnostic);
        if (SelectedBase?.Preset is { } source && Matches.Count == 0)
            Log($"基础预设 {source.Name} 没有匹配的工具链。");
    }

    [RelayCommand]
    private Task VerifyAsync() => PerformAsync("验证工具链", token =>
        WorkbenchProject.VerifyAsync(NeedScan().CMake,
            InspectedTool ?? SelectedTool ?? throw new InvalidOperationException("请选择工具链。"), token, Log));

    [RelayCommand]
    private Task RepairVsCodeAsync() => RepairIdeAsync(visualStudio: false);

    [RelayCommand]
    private Task RepairVisualStudioAsync() => RepairIdeAsync(visualStudio: true);

    private Task RepairIdeAsync(bool visualStudio) =>
        PerformAsync(visualStudio ? "修复 Visual Studio 预设" : "修复 VS Code 预设", async token =>
    {
        var opened = NeedProject();
        var preferred = SelectedTool;
        await ScanCoreAsync(DeepScan, token);
        var repaired = await PresetRepair.RepairAsync(opened.Source, NeedScan(), preferred, token, Log);
        if (repaired.Count == 0)
            throw new InvalidOperationException("没有生成本机预设，请查看工具链诊断。");
        RefreshProjectPresets();
        Log($"已修复 {repaired.Count} 组预设，Visual Studio 和 VS Code 共用 CMakeUserPresets.json。");
        if (visualStudio)
        {
            await PresetRepair.CheckVisualStudioAsync(repaired, token, Log);
            Log("在 Visual Studio 工具栏中选择所需的 workbench-* 配置预设，以及同名的构建预设。");
        }
        else
            Log("在 VS Code 的 CMake: Select Configure Preset 中选择所需的 workbench-* 预设。");
    });

    [RelayCommand]
    private Task SavePresetAsync() => PerformAsync("保存本机预设", _ =>
    {
        var draft = MakePlan();
        Presets.Save(draft);
        RefreshProjectPresets();
        ResetBuild();
        BinaryDirectory = draft.Binary;
        return Task.CompletedTask;
    });

    [RelayCommand]
    private Task ConfigureAsync() => PerformAsync("配置项目", async token =>
    {
        var draft = MakePlan();
        ResetBuild();
        Artifacts = await WorkbenchProject.ConfigureAsync(draft, token, Log);
        configuredDraft = draft;
        BinaryDirectory = draft.Binary;
        SelectedArtifact = Artifacts.FirstOrDefault(item => item.Name == ProjectTitle) ?? Artifacts.FirstOrDefault();
        RefreshProjectPresets();
    });

    [RelayCommand]
    private Task BuildAsync() => PerformAsync("构建项目", async token =>
    {
        var configured = CurrentPlan();
        await WorkbenchProject.BuildAsync(configured, token, Log);
        var preferred = SelectedArtifact?.Name;
        Artifacts = WorkbenchProject.ReadTargets(configured);
        SelectedArtifact = Artifacts.FirstOrDefault(item => item.Name == preferred && File.Exists(item.Path))
            ?? Artifacts.FirstOrDefault(item => item.Name == ProjectTitle && File.Exists(item.Path))
            ?? Artifacts.FirstOrDefault(item => File.Exists(item.Path)) ?? Artifacts.FirstOrDefault();
    });

    [RelayCommand]
    private Task RunAsync() => PerformAsync("运行目标", token =>
    {
        var configured = CurrentPlan();
        var target = SelectedArtifact ?? throw new InvalidOperationException("请选择已构建的可执行目标。");
        return WorkbenchProject.RunAsync(configured, target, ParseWindowsArguments(RunArguments), RunDirectory, token, Log);
    });

    [RelayCommand]
    private Task LoadSavedAsync() => PerformAsync("加载本机预设", _ =>
    {
        var saved = SelectedSaved ?? throw new InvalidOperationException("请从已保存的预设中选择一项。");
        if (!saved.Managed)
            throw new InvalidOperationException("请在编辑器中将这个预设选择为基础预设。");
        var opened = NeedProject();
        var savedBuild = opened.Build.SingleOrDefault(item => item.Name == saved.Name && item.Managed);
        var parent = Presets.Strings(saved.Definition["inherits"]).FirstOrDefault();
        SelectedBase = BaseChoices.FirstOrDefault(item => item.Preset?.Name == parent) ?? BaseChoices[0];
        var parentBuild = Presets.BuildParent(savedBuild);
        SelectedBuildBase = BuildChoices.FirstOrDefault(item => item.Preset?.Name == parentBuild) ?? BuildChoices[0];

        PresetName = saved.Name;
        Configuration = Presets.Value(savedBuild?.Effective["configuration"])
            ?? Presets.Value(saved.Effective["cacheVariables"]?["CMAKE_BUILD_TYPE"]) ?? "Debug";
        var selectedMatches = Matches;
        var cxx = Presets.Value(saved.Effective["cacheVariables"]?["CMAKE_CXX_COMPILER"]);
        var instance = Presets.Value(saved.Effective["cacheVariables"]?["CMAKE_GENERATOR_INSTANCE"]);
        SelectedTool = selectedMatches.Where(candidate => candidate.Generator == saved.Generator).FirstOrDefault(candidate =>
            cxx is not null && SamePath(cxx, candidate.Cxx) ||
            instance is not null && SamePath(instance, candidate.Root) &&
            (saved.Architecture == "Win32" ? "x86" : saved.Architecture) == candidate.Architecture)
            ?? selectedMatches.FirstOrDefault();
        CacheVariables.Clear();
        foreach (var (key, content) in saved.Definition["cacheVariables"] as JsonObject ?? [])
        {
            if (key is "CMAKE_BUILD_TYPE" or "CMAKE_GENERATOR_INSTANCE" or "CMAKE_C_COMPILER" or
                "CMAKE_CXX_COMPILER" or "CMAKE_MAKE_PROGRAM" or "CMAKE_RC_COMPILER")
                continue;
            CacheVariables.Add(new() { Name = key,
                Type = content is JsonObject ? Presets.Value(content["type"]) ?? "STRING"
                    : content is null ? "UNSET" : IsBoolean(content) ? "BOOL" : "STRING",
                Value = Presets.Value(content) ?? "" });
        }
        EnvironmentVariables.Clear();
        foreach (var (key, content) in saved.Definition["environment"] as JsonObject ?? [])
        {
            var value = Presets.Value(content);
            if (key.Equals("PATH", StringComparison.OrdinalIgnoreCase) && cxx is not null && instance is null)
            {
                if (value is null || Presets.LocalPathOverride(saved) is not { } path)
                    continue;
                value = path;
            }
            EnvironmentVariables.Add(new() { Name = key, Type = value is null ? "UNSET" : "STRING", Value = value ?? "" });
        }
        if (savedBuild is not null)
        {
            BuildTargets = string.Join(", ", Presets.Strings(savedBuild.Effective["targets"]));
            Jobs = Presets.Value(savedBuild.Effective["jobs"]) ?? "";
        }
        ResetBuild();
        var draft = MakePlan();
        BinaryDirectory = draft.Binary;
        if (File.Exists(Path.Combine(draft.Binary, "CMakeCache.txt")))
        {
            try
            {
                Artifacts = WorkbenchProject.ReadTargets(opened.LoadPlan(NeedScan(), saved.Name));
                configuredDraft = draft;
                SelectedArtifact = Artifacts.FirstOrDefault(item => item.Name == ProjectTitle) ?? Artifacts.FirstOrDefault();
            }
            catch (InvalidOperationException error)
            {
                Log(error.Message);
            }
        }
        return Task.CompletedTask;
    });

    [RelayCommand]
    private Task RefreshGitAsync() => PerformAsync("刷新 Git", async token =>
        GitStatus = await WorkbenchProject.GitStatusAsync(NeedProject().Source, token));

    [RelayCommand]
    private void Cancel()
    {
        if (!CanCancel)
            return;
        CanCancel = false;
        Status = "正在取消…";
        operation?.Cancel();
    }

    public void Close()
    {
        operation?.Cancel();
        logTimer.Stop();
    }

    private BuildPlan MakePlan()
    {
        var opened = NeedProject();
        var scanned = NeedScan();
        var tool = SelectedTool ?? throw new InvalidOperationException("没有匹配的工具链。请扫描或导入安装目录。");
        var configurationName = Configuration.Trim();
        int? parallelism = null;
        if (!string.IsNullOrWhiteSpace(Jobs))
        {
            if (!int.TryParse(Jobs, out var number) || number <= 0)
                throw new InvalidOperationException("并行数必须为正整数。");
            parallelism = number;
        }
        var targets = BuildTargets.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return opened.Plan(scanned, tool, new(PresetName.Trim(), configurationName, SelectedBase?.Preset,
            SelectedBuildBase?.Preset, ReadParameters(CacheVariables, true), ReadParameters(EnvironmentVariables, false),
            targets, parallelism));
    }

    private BuildPlan CurrentPlan()
    {
        var current = MakePlan();
        var saved = NeedProject().LoadPlan(NeedScan(), current.PresetName);
        if (!string.Equals(current.Binary, saved.Binary, StringComparison.OrdinalIgnoreCase) ||
            configuredDraft is not null && configuredDraft.PresetName == saved.PresetName &&
            (!JsonNode.DeepEquals(current.ConfigurePreset, configuredDraft.ConfigurePreset) ||
             !JsonNode.DeepEquals(current.BuildPreset, configuredDraft.BuildPreset)))
            throw new InvalidOperationException("预设参数已更改，请重新配置再构建或运行。");
        BinaryDirectory = saved.Binary;
        return saved;
    }

    private void ResetBuild()
    {
        configuredDraft = null;
        BinaryDirectory = "尚未配置";
        Artifacts = [];
        SelectedArtifact = null;
    }

    private void RefreshMatches()
    {
        var previous = SelectedTool;
        Matches = project?.Matches(Candidates, SelectedBase?.Preset) ?? Candidates;
        SelectedTool = previous is not null && Matches.Contains(previous) ? previous : Matches.FirstOrDefault();
    }

    private void RefreshProjectPresets()
    {
        project = Presets.Read(NeedProject().Source);
        RefreshPresetLists(false);
    }

    private void RefreshPresetLists(bool refreshChoices = true)
    {
        var opened = NeedProject();
        AvailablePresets = opened.Configure;
        AvailableBuildPresets = opened.Build;
        SelectedSaved = opened.Configure.FirstOrDefault(item => item.Managed && item.Name == PresetName);
        if (refreshChoices)
            BaseChoices = [new("从空白创建", null), .. opened.Configure.Where(item => !item.Managed)
                .Select(item => new PresetChoice(item.Name, item))];
    }

    private async Task PerformAsync(string label, Func<CancellationToken, Task> action)
    {
        if (IsBusy)
            return;
        using var cancellation = new CancellationTokenSource();
        operation = cancellation;
        IsBusy = true;
        CanCancel = true;
        StatusKind = OperationStatus.Working;
        Status = label + "…";
        Log("── " + label + " ──");
        try
        {
            await action(cancellation.Token);
            StatusKind = OperationStatus.Succeeded;
            Status = label + "完成";
        }
        catch (OperationCanceledException)
        {
            StatusKind = OperationStatus.Ready;
            Status = "操作已取消";
        }
        catch (Exception error)
        {
            StatusKind = OperationStatus.Failed;
            Status = label + "失败";
            foreach (var line in error.Message.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                Log(line);
        }
        finally
        {
            Log(Status);
            FlushLog();
            CanCancel = false;
            IsBusy = false;
            operation = null;
        }
    }

    private void Log(string line)
    {
        lock (pendingLog)
        {
            if (pendingLog.Count == LogLineLimit)
                pendingLog.Dequeue();
            pendingLog.Enqueue(line);
        }
    }

    private void FlushLog()
    {
        string[] buffered;
        lock (pendingLog)
        {
            buffered = pendingLog.ToArray();
            pendingLog.Clear();
        }
        if (buffered.Length == LogLineLimit)
            logLines.Clear();
        while (logLines.Count + buffered.Length > LogLineLimit)
            logLines.RemoveAt(0);
        foreach (var line in buffered)
            logLines.Add(line);
    }

    private Presets NeedProject() => project ?? throw new InvalidOperationException("请先打开 CMake 项目。");
    private ToolchainScan NeedScan() => scan ?? throw new InvalidOperationException("请先扫描工具链。");

    private static string? ChooseDirectory(string current)
    {
        var dialog = new OpenFolderDialog { Title = "选择文件夹", Multiselect = false };
        if (Directory.Exists(current))
            dialog.InitialDirectory = current;
        return dialog.ShowDialog(Application.Current.MainWindow) == true ? dialog.FolderName : null;
    }

    private static string InitialDirectory()
    {
        var requested = System.Environment.GetCommandLineArgs().Skip(1).FirstOrDefault();
        if (requested is not null)
            return requested;
        for (var dir = new DirectoryInfo(System.Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "CMakeLists.txt")))
                return dir.FullName;
        return "";
    }

    private static bool SamePath(string value, string? path) => path is not null &&
        string.Equals(Path.GetFullPath(value), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

    private static bool IsBoolean(JsonNode content) =>
        content is JsonValue json && json.TryGetValue<bool>(out _);

    private static IReadOnlyList<ParameterPreview> Preview(Preset? configure, Preset? build)
    {
        var result = new List<ParameterPreview>();
        foreach (var preset in new[] { configure, build })
        {
            if (preset is null)
                continue;
            var kind = preset == configure ? "配置" : "构建";
            foreach (var field in new[] { "generator", "architecture", "toolset", "binaryDir", "configuration", "jobs", "targets" })
                if (preset.Effective[field] is { } value)
                    result.Add(new(field, Presets.Value(value) ?? string.Join(", ", Presets.Strings(value)),
                        kind + " · " + Origin(preset, field)));
            foreach (var map in new[] { "cacheVariables", "environment" })
                foreach (var (key, value) in preset.Effective[map] as JsonObject ?? [])
                    result.Add(new(key, Presets.Value(value) ?? "取消继承", kind + " · " + Origin(preset, map, key)));
        }
        return result;

        static string Origin(Preset preset, string field, string? key = null)
        {
            var definition = preset.Definition;
            var defined = key is null ? definition.ContainsKey(field)
                : definition[field] is JsonObject map && map.ContainsKey(key);
            return defined ? preset.Name : "继承自 " + string.Join(", ", Presets.Strings(definition["inherits"]));
        }
    }

    private static Dictionary<string, JsonNode?> ReadParameters(IEnumerable<ParameterRow> rows, bool cache)
    {
        var result = new Dictionary<string, JsonNode?>(cache ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var name = row.Name.Trim();
            if (name.Length == 0)
                continue;
            if (name.Contains('=') || name.Any(char.IsControl))
                throw new InvalidOperationException($"无效的参数名称：{name}");
            var type = row.Type.Trim().ToUpperInvariant();
            if (cache ? !CacheTypes.Contains(type) : type is not ("STRING" or "UNSET"))
                throw new InvalidOperationException($"参数 {name} 的类型无效：{type}");
            JsonNode? value = type == "UNSET" ? null : JsonValue.Create(row.Value);
            if (cache && value is not null)
                value = new JsonObject { ["type"] = type, ["value"] = row.Value };
            if (!result.TryAdd(name, value))
                throw new InvalidOperationException($"参数 {name} 重复。");
        }
        return result;
    }

    private static string[] ParseWindowsArguments(string argumentText)
    {
        if (string.IsNullOrWhiteSpace(argumentText))
            return [];
        var pointer = CommandLineToArgvW("program.exe " + argumentText, out var count);
        if (pointer == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var args = new string[count - 1];
            for (var i = 1; i < count; i++)
                args[i - 1] = System.Runtime.InteropServices.Marshal.PtrToStringUni(
                    System.Runtime.InteropServices.Marshal.ReadIntPtr(pointer, i * IntPtr.Size))!;
            return args;
        }
        finally { LocalFree(pointer); }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
