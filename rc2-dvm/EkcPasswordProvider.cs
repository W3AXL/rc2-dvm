using System.Text;

using Serilog;

namespace rc2_dvm
{
    /// <summary>
    /// Finds the password for an EKC container without it ever living in the main config file.
    /// Sources are tried in this order:
    ///   1. A password file (explicit path in the config)
    ///   2. A systemd credential named "ekc-password" ($CREDENTIALS_DIRECTORY, see LoadCredential= / LoadCredentialEncrypted=)
    ///   3. An environment variable (name set in the config, default RC2DVM_EKC_PASSWORD)
    ///   4. An interactive masked prompt, if enabled and a terminal is attached
    /// </summary>
    internal static class EkcPasswordProvider
    {
        private const string SYSTEMD_CREDENTIAL_NAME = "ekc-password";

        /// <summary>
        /// Resolve the container password
        /// </summary>
        /// <returns>The password, or null if no source provided one</returns>
        public static string? Resolve(EncryptionConfigObject config, string containerPath)
        {
            // 1. Explicit password file
            if (!string.IsNullOrWhiteSpace(config.KeyFilePasswordFile))
            {
                string? fromFile = ReadPasswordFile(config.KeyFilePasswordFile);
                if (fromFile != null)
                    return fromFile;
                Log.Logger.Warning("EKC password file {file:l} could not be used", config.KeyFilePasswordFile);
            }

            // 2. systemd credential
            string? credDir = Environment.GetEnvironmentVariable("CREDENTIALS_DIRECTORY");
            if (!string.IsNullOrEmpty(credDir))
            {
                string credPath = Path.Combine(credDir, SYSTEMD_CREDENTIAL_NAME);
                if (File.Exists(credPath))
                {
                    string? fromCred = ReadPasswordFile(credPath);
                    if (fromCred != null)
                        return fromCred;
                }
            }

            // 3. Environment variable
            if (!string.IsNullOrWhiteSpace(config.KeyFilePasswordEnv))
            {
                string? fromEnv = Environment.GetEnvironmentVariable(config.KeyFilePasswordEnv);
                if (!string.IsNullOrEmpty(fromEnv))
                    return fromEnv;
            }

            // 4. Interactive prompt
            if (config.KeyFilePrompt && !Console.IsInputRedirected)
                return Prompt(containerPath);

            return null;
        }

        /// <summary>
        /// Read a password from a file. Only trailing CR/LF are removed, since a password may legitimately contain spaces
        /// </summary>
        private static string? ReadPasswordFile(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return null;
                if (new FileInfo(path).Length > 4096)
                {
                    Log.Logger.Warning("EKC password file {file:l} is unexpectedly large, ignoring", path);
                    return null;
                }

                // On Unix, warn if other accounts can read the file. This is a warning rather than a refusal because container
                // secret mounts (docker/k8s) are often world-readable inside an otherwise isolated container
                if (!OperatingSystem.IsWindows())
                {
                    UnixFileMode mode = File.GetUnixFileMode(path);
                    const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                                                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                    if ((mode & others) != 0)
                        Log.Logger.Warning("EKC password file {file:l} is accessible by other users (mode {mode}), consider chmod 600", path, mode);
                }

                string text = File.ReadAllText(path, Encoding.UTF8).TrimEnd('\r', '\n');
                return text.Length > 0 ? text : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log.Logger.Warning("Could not read EKC password file {file:l}: {reason:l}", path, ex.GetType().Name);
                return null;
            }
        }

        /// <summary>
        /// Prompt for the password on the terminal without echoing it
        /// </summary>
        private static string? Prompt(string containerPath)
        {
            Console.Write($"Password for EKC container {containerPath}: ");
            StringBuilder sb = new StringBuilder();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                    break;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (sb.Length > 0)
                        sb.Length--;
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    sb.Append(key.KeyChar);
                }
            }
            Console.WriteLine();
            return sb.Length > 0 ? sb.ToString() : null;
        }
    }
}