using System.Text;
using Workbench.Core;

Console.OutputEncoding = Encoding.UTF8;
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
var token = cancellation.Token;
try
{
    if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
    {
        Console.WriteLine("""
            CMake Workbench
              scan [--import DIR] [--deep] [--cmake EXE]
              info PROJECT
              repair PROJECT [--visual-studio] [--import DIR] [--deep] [--cmake EXE]
              verify [--tool N] [--import DIR] [--cmake EXE]
              configure PROJECT [--base PRESET] [--name NAME] [--config CONFIG] [--tool N]
                                [--target NAME] [--jobs N] [--import DIR] [--deep] [--cmake EXE]
              build PROJECT [--name NAME] [--import DIR] [--cmake EXE]
              run PROJECT [--name NAME] [--target NAME] [--cwd DIR] [--import DIR] [--cmake EXE] [-- ARGS...]
            --tool 从 1 开始。未指定 --name 时使用 workbench-local。
            """);
        return 0;
    }

    var command = args[0];
    var rest = args.Skip(1).ToArray();
    var separator = Array.IndexOf(rest, "--");
    var launchArguments = separator >= 0 ? rest[(separator + 1)..] : [];
    if (separator >= 0)
        rest = rest[..separator];
    var source = Environment.CurrentDirectory;
    if (command is "info" or "configure" or "build" or "run" or "repair")
    {
        if (rest.Length == 0 || rest[0].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("请指定项目目录。");
        source = rest[0];
        rest = rest[1..];
    }
    var options = new Dictionary<string, string?>();
    for (var index = 0; index < rest.Length; index++)
    {
        var option = rest[index];
        if (option == "--deep" || (command == "repair" && option == "--visual-studio"))
            options.Add(option, null);
        else if (option is "--base" or "--name" or "--config" or "--tool" or "--target" or "--jobs" or "--import" or "--cmake" or "--cwd")
        {
            if (++index >= rest.Length || rest[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{option} 需要一个值。");
            options.Add(option, rest[index]);
        }
        else
            throw new ArgumentException($"未知参数：{option}");
    }
    string? Option(string key) => options.GetValueOrDefault(key);

    if (command == "info")
    {
        var info = Presets.Read(source);
        Console.WriteLine(info.Source);
        foreach (var preset in info.Configure)
            Console.WriteLine($"{preset.Name,-28} {preset.Generator,-25} {preset.Architecture}");
        Console.WriteLine(await WorkbenchProject.GitStatusAsync(info.Source, token));
        return 0;
    }

    if (command is not ("scan" or "verify" or "configure" or "build" or "run" or "repair"))
        throw new ArgumentException($"未知命令：{command}");

    var scan = await Toolchains.ScanAsync(Option("--import"), options.ContainsKey("--deep"), token, Option("--cmake"));
    foreach (var line in scan.Diagnostics)
        Console.Error.WriteLine(line);
    if (command == "scan")
    {
        Console.WriteLine($"CMake {scan.CMakeVersion} · {scan.CMake}");
        for (var i = 0; i < scan.Candidates.Count; i++)
            Console.WriteLine($"{i + 1}. {scan.Candidates[i].Label} · {scan.Candidates[i].Root}");
        return scan.Candidates.Count > 0 ? 0 : 1;
    }
    if (command == "repair")
    {
        var repaired = await PresetRepair.RepairAsync(source, scan, null, token, Console.WriteLine);
        if (repaired.Count == 0)
            throw new InvalidOperationException("没有生成本机预设，请查看工具链诊断。");
        if (options.ContainsKey("--visual-studio"))
            await PresetRepair.CheckVisualStudioAsync(repaired, token, Console.WriteLine);
        Console.WriteLine("在 Visual Studio 工具栏选择所需的 workbench-* 配置预设和同名的构建预设。");
        Console.WriteLine("在 VS Code 中使用 CMake: Select Configure Preset 选择对应的 workbench-* 预设。");
        return 0;
    }

    Toolchain SelectTool(Presets? project = null, Preset? preset = null)
    {
        if (Option("--tool") is { } number)
        {
            if (!int.TryParse(number, out var index) || index < 1 || index > scan.Candidates.Count)
                throw new ArgumentException("--tool 超出扫描列表的范围。");
            return scan.Candidates[index - 1];
        }
        return (project?.Matches(scan.Candidates, preset) ?? scan.Candidates).FirstOrDefault()
            ?? throw new InvalidOperationException("没有匹配的工具链。请先运行 scan 或指定 --import。");
    }

    if (command == "verify")
    {
        await WorkbenchProject.VerifyAsync(scan.CMake, SelectTool(), token, Console.WriteLine);
        Console.WriteLine("工具链验证通过。");
        return 0;
    }

    var project = Presets.Read(source);
    var name = Option("--name") ?? "workbench-local";
    if (command == "configure")
    {
        var configure = Option("--base") is { } baseName
            ? project.Configure.SingleOrDefault(preset => preset.Name == baseName)
                ?? throw new InvalidOperationException($"找不到基础预设 {baseName}。")
            : project.Configure.FirstOrDefault(preset => !preset.Managed && !preset.Hidden &&
                project.Matches(scan.Candidates, preset).Count > 0);
        var toolchain = SelectTool(project, configure);
        var configuration = Option("--config") ?? Presets.Value(configure?.Effective["cacheVariables"]?["CMAKE_BUILD_TYPE"])
            ?? Presets.Value(project.BuildFor(configure, "Debug")?.Effective["configuration"]) ?? "Debug";
        var targets = Option("--target") is { } target ? new[] { target } : [];
        int? jobs = Option("--jobs") is { } count ? int.Parse(count, System.Globalization.CultureInfo.InvariantCulture) : null;
        var plan = project.Plan(scan, toolchain, new(name, configuration, configure,
            project.BuildFor(configure, configuration), new Dictionary<string, System.Text.Json.Nodes.JsonNode?>(),
            new Dictionary<string, System.Text.Json.Nodes.JsonNode?>(), targets, jobs));
        var artifacts = await WorkbenchProject.ConfigureAsync(plan, token, Console.WriteLine);
        Console.WriteLine($"预设：{plan.PresetName} · {plan.Toolchain.Label}\n构建目录：{plan.Binary}");
        foreach (var artifact in artifacts)
            Console.WriteLine($"{artifact.Label} · {artifact.Path}");
    }
    else
    {
        var plan = project.LoadPlan(scan, name);
        if (command == "build")
            await WorkbenchProject.BuildAsync(plan, token, Console.WriteLine);
        else
        {
            var targets = WorkbenchProject.ReadTargets(plan);
            var target = Option("--target") is { } targetName
                ? targets.SingleOrDefault(item => item.Name == targetName)
                : targets.FirstOrDefault(item => File.Exists(item.Path));
            if (target is null)
                throw new InvalidOperationException("找不到可运行目标。请先构建，或使用 --target 指定目标。");
            await WorkbenchProject.RunAsync(plan, target, launchArguments, Option("--cwd"), token, Console.WriteLine);
        }
    }
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("操作已取消。");
    return 130;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
