using System.Diagnostics;
using System.Globalization;

namespace Imperial2030.LoadTester;

/// <summary>
/// Periodically samples live EC2 Docker container CPU/RAM and host load over SSH
/// so server resource graphs align with client latency & concurrency timelines.
/// </summary>
public sealed class ServerMonitor
{
    private const string RemoteSampleCommand =
        "sudo docker stats --no-stream --format '{{.Name}}|{{.CPUPerc}}|{{.MemUsage}}' && echo '---LOAD---' && cat /proc/loadavg && echo '---MEM---' && free -m | awk '/^Mem:/ {print $2, $3}'";

    private readonly LoadTestConfig _config;
    private readonly MetricsCollector _metrics;

    public ServerMonitor(LoadTestConfig config, MetricsCollector metrics)
    {
        _config = config;
        _metrics = metrics;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_config.SshHost)) return;

        Console.WriteLine($"[Monitor] Sampling EC2 metrics from {_config.SshHost} every {_config.ServerSampleIntervalSeconds}s");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var sample = await CollectOnceAsync(ct);
                if (sample != null)
                {
                    _metrics.RecordServerSample(sample);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Monitor] SSH sample warning: {ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_config.ServerSampleIntervalSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<ServerMetricSample?> CollectOnceAsync(CancellationToken ct)
    {
        using var proc = new Process();
        proc.StartInfo.FileName = "ssh";
        proc.StartInfo.UseShellExecute = false;
        proc.StartInfo.RedirectStandardOutput = true;
        proc.StartInfo.RedirectStandardError = true;
        proc.StartInfo.CreateNoWindow = true;

        if (!string.IsNullOrWhiteSpace(_config.SshKeyPath))
        {
            proc.StartInfo.ArgumentList.Add("-i");
            proc.StartInfo.ArgumentList.Add(_config.SshKeyPath);
        }
        proc.StartInfo.ArgumentList.Add("-o");
        proc.StartInfo.ArgumentList.Add("BatchMode=yes");
        proc.StartInfo.ArgumentList.Add("-o");
        proc.StartInfo.ArgumentList.Add("ConnectTimeout=5");
        proc.StartInfo.ArgumentList.Add("-o");
        proc.StartInfo.ArgumentList.Add("StrictHostKeyChecking=accept-new");
        proc.StartInfo.ArgumentList.Add(_config.SshHost!);
        proc.StartInfo.ArgumentList.Add(RemoteSampleCommand);

        proc.Start();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

        await proc.WaitForExitAsync(timeoutCts.Token);
        string stdout = await stdoutTask;
        _ = await stderrTask;

        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return null;
        return ParseSample(stdout);
    }

    public static ServerMetricSample ParseSample(string output)
    {
        double appCpu = 0, appMem = 0, pgCpu = 0, pgMem = 0, nginxCpu = 0, nginxMem = 0;
        double load1m = 0, hostUsed = 0, hostTotal = 0;

        string section = "docker";
        foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line == "---LOAD---") { section = "load"; continue; }
            if (line == "---MEM---") { section = "mem"; continue; }

            if (section == "docker")
            {
                var parts = line.Split('|');
                if (parts.Length < 3) continue;
                string name = parts[0].ToLowerInvariant();
                double cpu = ParsePercent(parts[1]);
                double mem = ParseMemUsageMiB(parts[2]);

                if (name.Contains("app")) { appCpu = cpu; appMem = mem; }
                else if (name.Contains("postgres") || name.Contains("db")) { pgCpu = cpu; pgMem = mem; }
                else if (name.Contains("nginx")) { nginxCpu = cpu; nginxMem = mem; }
            }
            else if (section == "load")
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var l))
                {
                    load1m = l;
                }
            }
            else if (section == "mem")
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out hostTotal);
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out hostUsed);
                }
            }
        }

        return new ServerMetricSample(
            DateTime.UtcNow,
            Math.Round(appCpu, 1),
            Math.Round(appMem, 1),
            Math.Round(pgCpu, 1),
            Math.Round(pgMem, 1),
            Math.Round(nginxCpu, 1),
            Math.Round(nginxMem, 1),
            Math.Round(load1m, 2),
            Math.Round(hostUsed, 1),
            Math.Round(hostTotal, 1));
    }

    private static double ParsePercent(string text)
    {
        var clean = text.Trim().TrimEnd('%');
        return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static double ParseMemUsageMiB(string text)
    {
        // Format: "212.4MiB / 1.79GiB" or "1.05GiB / 1.79GiB"
        var left = text.Split('/')[0].Trim();
        if (left.EndsWith("GiB", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(left[..^3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var gib))
        {
            return gib * 1024.0;
        }
        if (left.EndsWith("MiB", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(left[..^3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mib))
        {
            return mib;
        }
        if (left.EndsWith("KiB", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(left[..^3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var kib))
        {
            return kib / 1024.0;
        }
        return 0;
    }
}
