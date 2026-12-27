using System.ComponentModel;
using System.Diagnostics;

namespace Reeve.IntegrationTests;

internal static class DockerDaemon
{
    public static bool IsReachable()
    {
        var reachable = Answers();
        if (!reachable && Environment.GetEnvironmentVariable("CI") == "true")
        {
            throw new InvalidOperationException("No Docker daemon is reachable. In CI these tests never skip.");
        }

        return reachable;
    }

    private static bool Answers()
    {
        try
        {
            using var docker = Process.Start(new ProcessStartInfo("docker", "version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (docker is null)
            {
                return false;
            }

            if (!docker.WaitForExit(TimeSpan.FromSeconds(5)))
            {
                docker.Kill(entireProcessTree: true);
                return false;
            }

            return docker.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }
}
