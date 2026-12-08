using System.Text.Json;
using CP6.Agent.M0.FrameworkProbe;

if (args.Length == 4 && Guid.TryParseExact(args[1], "N", out var workerRun))
{
    await Verify.Worker(args[0], workerRun, args[2], args[3]);
    return;
}

Verify.That(args.Length == 0, "主进程无需参数");
Verify.That(Directory.GetFileSystemEntries("/sys/class/net").Select(Path.GetFileName).SequenceEqual(["lo"]),
    "运行环境仅有回环接口");

var run = Guid.NewGuid();
await using var migration = await Checkpoint.Open(run, migration: true);
ProbeReport report;
try
{
    await migration.Create(run);
    await using var db = await Checkpoint.Open(run);
    report = await new Scenarios(db, run).Run();
}
finally
{
    await migration.Drop(run);
    Verify.That(!await migration.Exists(run), "精确清理临时 schema");
}

var output = Checkpoint.EnvironmentValue("CP6_AGENT_PROBE_OUTPUT");
var path = Path.Combine(output, $"{Adapter.Name}-comparison.json");
await File.WriteAllTextAsync(path, JsonSerializer.Serialize(report with { SchemaRemoved = true },
    new JsonSerializerOptions(Fixture.Json) { WriteIndented = true }));
Console.WriteLine($"{Adapter.Name}: 用例={report.Cases.Length}, 模型调用={report.Cases.Sum(c => c.ModelCalls)}, "
    + $"正式采用={report.Adoptions.Length}, CP6 工具执行={report.Cases.Sum(c => c.ToolExecutions)}, "
    + $"SDK 工具执行={report.Cases.Sum(c => c.SdkToolExecutions)}, schema 已清理");
