using System.Diagnostics;
using System.IO;
using System.Text;
using OoWinConfig.Models;

namespace OoWinConfig.Services;

public interface ISshRunner
{
    Task<SshResult> RunAsync(SshTarget target, string command, string? input, TimeSpan timeout);
}

/// <summary>Runs the Windows OpenSSH client so Host aliases, keys, agent and ProxyJump behave as in a terminal.</summary>
public sealed class SshRunner : ISshRunner
{
    private const int MaximumOutputBytes = 200 * 1024 * 1024;

    public async Task<SshResult> RunAsync(SshTarget target, string command, string? input, TimeSpan timeout)
    {
        var bundled = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        var startInfo = new ProcessStartInfo(File.Exists(bundled) ? bundled : "ssh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (File.Exists(target.ConfigPath))
        {
            startInfo.ArgumentList.Add("-F");
            startInfo.ArgumentList.Add(target.ConfigPath);
        }

        // BatchMode: never wait for a password or accept an unknown host key behind the user's back.
        foreach (var option in new[] { "BatchMode=yes", "ConnectTimeout=10", "ServerAliveInterval=5", "ServerAliveCountMax=3", "ClearAllForwardings=yes", "RemoteCommand=none" })
        {
            startInfo.ArgumentList.Add("-o");
            startInfo.ArgumentList.Add(option);
        }

        startInfo.ArgumentList.Add("-T");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(target.Alias);
        startInfo.ArgumentList.Add(command);

        using var process = Process.Start(startInfo) ?? throw new IOException("Could not start ssh.");
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            var output = ReadLimitedAsync(process.StandardOutput.BaseStream, cancellation.Token);
            var error = process.StandardError.ReadToEndAsync(cancellation.Token);
            try
            {
                if (input is not null)
                {
                    await process.StandardInput.BaseStream.WriteAsync(new UTF8Encoding(false).GetBytes(input), cancellation.Token);
                }

                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // ssh exited before reading everything; its exit code and stderr explain why.
            }

            var bytes = await output;
            await process.WaitForExitAsync(cancellation.Token);
            return new SshResult(process.ExitCode, bytes, await error);
        }
        catch (OperationCanceledException)
        {
            throw new IOException($"SSH did not finish within {timeout.TotalSeconds:0} seconds.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, token)) > 0)
        {
            if (buffer.Length + read > MaximumOutputBytes)
            {
                throw new IOException("Remote output is larger than 200 MB.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
