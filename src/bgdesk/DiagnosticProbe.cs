using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BgDesk;

// The watchdog lives in a different process from the status probe, so a hung probe can be bounded.
static class DiagnosticProbe
{
    public static int Run(string? executable = null, int timeoutMilliseconds = 6000)
    {
        var result = new JsonObject();
        try
        {
            var start = new ProcessStartInfo(executable ?? Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.ArgumentList.Add("status");
            using var probe = Process.Start(start) ?? throw new InvalidOperationException("Unable to start status probe.");
            var output = probe.StandardOutput.ReadToEndAsync();
            var errors = probe.StandardError.ReadToEndAsync();
            if (!probe.WaitForExit(timeoutMilliseconds))
            {
                try { probe.Kill(); } catch { }
                Diagnostics.Failure("diagnose.status.timeout");
                result["statusProbe"] = "timed out";
            }
            else if (probe.ExitCode == 0)
            {
                result["statusProbe"] = "responded";
                result["status"] = JsonNode.Parse(output.GetAwaiter().GetResult());
            }
            else
            {
                result["statusProbe"] = "failed";
                result["exitCode"] = probe.ExitCode;
                Diagnostics.Failure("diagnose.status.failed");
            }
            // Drain stderr without copying possibly sensitive diagnostics into another output.
            if (probe.HasExited) _ = errors.GetAwaiter().GetResult();
        }
        catch (Exception ex) { Diagnostics.Failure("diagnose.failed", ex); result["statusProbe"] = "failed"; }
        Console.WriteLine(result.ToJsonString());
        return (string?)result["statusProbe"] == "responded" ? 0 : 1;
    }
}
