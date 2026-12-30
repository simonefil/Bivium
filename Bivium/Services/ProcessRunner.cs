using System.Diagnostics;
using System.Text;

namespace Bivium.Services
{
    /// <summary>
    /// Runs external commands without shell expansion
    /// </summary>
    internal static class ProcessRunner
    {
        #region Public Methods

        /// <summary>
        /// Runs a command to its end and collects its output; a cancellation terminates it
        /// </summary>
        /// <param name="command">Command to run</param>
        /// <param name="arguments">Command arguments</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Command result</returns>
        public static async Task<ProcessResult> RunAsync(string command, IEnumerable<string> arguments, CancellationToken cancellationToken = default)
        {
            using MemoryStream output = new MemoryStream();
            ProcessResult result = await RunAsync(command, arguments, output, cancellationToken).ConfigureAwait(false);
            return result with { Output = output.ToArray() };
        }

        /// <summary>
        /// Runs a command to its end while its output flows to a stream, at the pace of the stream; a cancellation terminates it
        /// </summary>
        /// <param name="command">Command to run</param>
        /// <param name="arguments">Command arguments</param>
        /// <param name="output">Destination of the standard output</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Command result without output</returns>
        public static async Task<ProcessResult> RunAsync(string command, IEnumerable<string> arguments, Stream output, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            ProcessStartInfo startInfo = new ProcessStartInfo(command, arguments);
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;

            using Process process = Process.Start(startInfo);
            try
            {
                // Both streams are drained together: a full pipe would block the command.
                // Every await leaves the caller context, so that Run can block on it.
                Task<string> errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.StandardOutput.BaseStream.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                string error = (await errorTask.ConfigureAwait(false)).Trim();
                await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

                if (process.ExitCode != 0 && error.Length == 0)
                    error = command + " failed with exit code " + process.ExitCode;
                return new ProcessResult(process.ExitCode, Array.Empty<byte>(), error);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
        }

        /// <summary>
        /// Runs a command synchronously
        /// </summary>
        /// <param name="command">Command to run</param>
        /// <param name="arguments">Command arguments</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <returns>Command result</returns>
        public static ProcessResult Run(string command, IEnumerable<string> arguments, CancellationToken cancellationToken = default)
        {
            return RunAsync(command, arguments, cancellationToken).GetAwaiter().GetResult();
        }

        #endregion
    }

    /// <summary>
    /// Result of an external command
    /// </summary>
    /// <param name="ExitCode">Process exit code</param>
    /// <param name="Output">Standard output</param>
    /// <param name="ErrorMessage">Standard error, or a generated message for a silent failure</param>
    internal sealed record ProcessResult(int ExitCode, byte[] Output, string ErrorMessage)
    {
        /// <summary>
        /// True if the command exited successfully
        /// </summary>
        public bool Success => this.ExitCode == 0;

        /// <summary>
        /// Reads the standard output as text
        /// </summary>
        /// <returns>Trimmed text</returns>
        public string GetOutputText() => Encoding.UTF8.GetString(this.Output).Trim();
    }
}
