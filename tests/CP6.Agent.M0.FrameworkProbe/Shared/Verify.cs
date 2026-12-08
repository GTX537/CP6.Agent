using System.Diagnostics;
using System.Reflection;

namespace CP6.Agent.M0.FrameworkProbe;

internal static class Verify
{
    internal static void That(bool condition, string description)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"验证失败：{description}。");
        }
    }

    internal static async Task StopWorker(Checkpoint db, Attempt attempt, string boundary)
    {
        await db.Trace(attempt, "worker-stopped", boundary);
        Console.WriteLine($"worker={Environment.ProcessId}, revision={attempt.Revision}, boundary={boundary}");
        await Console.Out.FlushAsync();
        using var process = Process.GetCurrentProcess();
        process.Kill();
        throw new InvalidOperationException("中断注入未停止子进程。");
    }

    internal static async Task<int> Child(Guid run, string verb, string revision, string boundary)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var argument in new[] { Assembly.GetExecutingAssembly().Location, verb, run.ToString("N"), revision, boundary })
        {
            info.ArgumentList.Add(argument);
        }

        using var worker = Process.Start(info) ?? throw new InvalidOperationException("无法启动子进程。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await worker.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!worker.HasExited)
            {
                worker.Kill();
                await worker.WaitForExitAsync();
            }

            throw new TimeoutException("探针子进程超时。");
        }

        That(worker.ExitCode == (verb == "interrupt" ? 137 : 0), $"{revision}/{verb} 退出码 {worker.ExitCode}");
        return worker.Id;
    }

    internal static async Task Worker(string verb, Guid run, string revision, string boundary)
    {
        await using var db = await Checkpoint.Open(run);
        var probe = new Probe(db);
        if (verb == "interrupt")
        {
            var attempt = await probe.Prepare(revision);
            if (boundary == "prepare")
            {
                await StopWorker(db, attempt, boundary);
            }

            That(await probe.Run(attempt, Operation.SuggestWrite, stopAfterFirstFrame: boundary == "send") == Outcome.Candidate,
                "中断前保存合成建议");
            if (boundary == "candidate")
            {
                await StopWorker(db, attempt, boundary);
            }

            That(boundary == "adopt" && await probe.Adopt(attempt), "中断前提交采用");
            await StopWorker(db, attempt, boundary);
            return;
        }

        That(verb == "recover", "合法的 worker 命令");
        var current = await db.Current(revision);
        await db.Trace(current, "worker-recovered", current.State);
        if (current.State == "adopted")
        {
            That(!await probe.Adopt(current), "已采用修订重复交付");
            return;
        }

        if (current.State == "sent")
        {
            current = await probe.Retry(current, "mock-b");
        }

        if (current.State == "prepared")
        {
            That(await probe.Run(current, Operation.SuggestWrite) == Outcome.Candidate, "恢复后的模型建议");
        }

        That(await probe.Adopt(current), "恢复后正式采用");
    }
}
