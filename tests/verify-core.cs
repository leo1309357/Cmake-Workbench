#:project ../src/Workbench.Core/Workbench.Core.csproj

using Workbench.Core;

var selectedCMake = args[2] == "-" ? null : args[2];
var importedToolchain = args[3] == "-" ? null : args[3];
var project = Presets.Read(args[0]);
var scan = await Toolchains.ScanAsync(importedToolchain, false, CancellationToken.None, selectedCMake);
var plan = project.LoadPlan(scan, "gnu-local");
var target = WorkbenchProject.ReadTargets(plan).Single();
try
{
    await WorkbenchProject.RunAsync(plan, target with { Name = "foreign-target" },
        [], null, CancellationToken.None);
    throw new InvalidOperationException("Run accepted a target outside the selected preset.");
}
catch (InvalidOperationException error) when (error.Message.Contains("所选程序不属于当前构建预设", StringComparison.Ordinal))
{
    Console.WriteLine("Stale target rejected.");
}

var streamed = 0;
var result = await ProcessRunner.RunAsync(args[1], ["-NoProfile", "-Command",
    "1..1024 | ForEach-Object { [Console]::WriteLine(('x' * 128) + $_) }"],
    project.Source, CancellationToken.None, _ => Interlocked.Increment(ref streamed), captureLimit: 8192);
if (result.ExitCode != 0 || streamed != 1024 || result.Output.Length > 16384 || !result.Output.TrimEnd().EndsWith("1024"))
    throw new InvalidOperationException("Output capture lost streamed lines or exceeded its size limit.");
Console.WriteLine("Output streamed with bounded capture.");

using var cancellation = new CancellationTokenSource();
var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var process = ProcessRunner.RunAsync(args[1], ["-NoProfile", "-Command",
    "[Console]::WriteLine('ready'); Start-Sleep -Seconds 60"],
    project.Source, cancellation.Token, line => { if (line == "ready") ready.TrySetResult(); });
try
{
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
}
finally
{
    cancellation.Cancel();
}
try
{
    await process.WaitAsync(TimeSpan.FromSeconds(10));
    throw new InvalidOperationException("The canceled process returned normally.");
}
catch (OperationCanceledException)
{
    Console.WriteLine("Process cancellation verified.");
}
