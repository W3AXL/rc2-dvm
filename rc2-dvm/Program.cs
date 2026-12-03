using System.CommandLine;
using System.Runtime.InteropServices;

using Serilog;
using Serilog.Events;

using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

using FneLogLevel = fnecore.LogLevel;

namespace rc2_dvm
{
    /// <summary>
    /// Enum for program exit codes
    /// </summary>
    public enum ERRNO : int
    {
        /// <summary>
        /// No errors, normal exit
        /// </summary>
        ENOERROR = 0,
        /// <summary>
        /// Bad command line options provided
        /// </summary>
        EBADOPTIONS = 1,
        /// <summary>
        /// No config file provided
        /// </summary>
        ENOCONFIG = 2,
        /// <summary>
        /// Config file malformed
        /// </summary>
        EBADCONFIG = 3,
        /// <summary>
        /// Unhandled exit code
        /// </summary>
        EUNHANDLED = 99
    }

    public class RC2DVM
    {
        /// <summary>
        /// Flag to indicate that the daemon should shutdown
        /// </summary>
        public static bool shutdown = false;
        /// <summary>
        /// Master configuration
        /// </summary>
        private static ConfigObject config;

        /// <summary>
        /// Gets the instance of the <see cref="ConfigObject"/>
        /// </summary>
        public static ConfigObject Configuration => config;

        /// <summary>
        /// Gets the <see cref="fnecore.LogLevel"/>
        /// </summary>
        public static FneLogLevel FneLogLevel
        {
            get;
            private set;
        } = FneLogLevel.INFO;

        /// <summary>
        /// FNE this instance is connected to
        /// </summary>
        public static PeerSystem fneSystem;

        /// <summary>
        /// List of configured virtual channels for this instance
        /// </summary>
        public static List<VirtualChannel> VirtualChannels = new List<VirtualChannel>();

        /// <summary>
        /// Key container used for all virtual channels
        /// </summary>
        public static KeyContainer keyContainer = new KeyContainer();

        /// <summary>
        /// Long-format version string
        /// </summary>
        public static readonly string SWVersionLong = $"RC2-DVM v{ThisAssembly.Git.SemVer.Major}.{ThisAssembly.Git.SemVer.Minor}.{ThisAssembly.Git.SemVer.Patch}{ThisAssembly.Git.SemVer.DashLabel} ({ThisAssembly.Git.Commit.ToUpper()})";

        /// <summary>
        /// Short-format version string
        /// </summary>
        public static readonly string SWVersionShort = $"RC2DVM_{ThisAssembly.Git.SemVer.Major}.{ThisAssembly.Git.SemVer.Minor}.{ThisAssembly.Git.SemVer.Patch}{ThisAssembly.Git.SemVer.DashLabel}";

        public static async Task<int> Main(string[] args)
        {
            // Config File Command Line Option
            string executingDirectory = System.AppContext.BaseDirectory;
            Option<FileInfo> configFile = new Option<FileInfo>("--config")
            {
                Description = "YAML configuration file to read",
                DefaultValueFactory = parseResult => new FileInfo(executingDirectory + "config.yml")
            };
            configFile.Aliases.Add("-c");

            // Root Command
            RootCommand root = new RootCommand("DVM FNE daemon for RadioConsole2");
            root.Options.Add(configFile);

            root.SetAction(parseResult =>
            {
                FileInfo config = parseResult.GetValue(configFile);
                ReadConfig(config);
            });

            // Start the handlers
            return await root.Parse(args).InvokeAsync();
        }

        public static void ReadConfig(FileInfo configFile)
        {
            try
            {
                // Open and parse config file
                using (FileStream stream = new FileStream(configFile.FullName, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    using (TextReader reader = new StreamReader(stream))
                    {
                        string yml = reader.ReadToEnd();

                        IDeserializer ymlDeserializer = new DeserializerBuilder()
                            .WithNamingConvention(CamelCaseNamingConvention.Instance)
                            //.IgnoreUnmatchedProperties()
                            .Build();

                        config = ymlDeserializer.Deserialize<ConfigObject>(yml);
                    }
                }

                // Start main runtime
                Runtime();
            }
            catch (FileNotFoundException)
            {
                Console.WriteLine($"Could not find config file {configFile.FullName}! Please ensure the file exists and try again");
                Environment.Exit((int)ERRNO.ENOCONFIG);
            }
            catch (Exception e)
            {
                Console.WriteLine($"Failed to read configuration file {configFile}\n{e.ToString()}");
                Environment.Exit((int)ERRNO.EBADCONFIG);
            }
        }

        public static void Runtime()
        {
            // Setup CTRL+C handler
            ManualResetEvent startShutdown = new ManualResetEvent(false);
            Console.CancelKeyPress += (sender, eventArgs) =>
            {
                eventArgs.Cancel = true;
                startShutdown.Set();
            };
            // Setup SIGTERM handler
            using PosixSignalRegistration sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                startShutdown.Set();
            });

            // Setup Logging
            LoggerConfiguration logConfig = new LoggerConfiguration();
            logConfig.MinimumLevel.Verbose();
            const string logTemplate = "{Level:u1}: {Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Message}{NewLine}{Exception}";

            // File Logging Config
            LogEventLevel fileLevel = LogEventLevel.Information;
            switch (config.Log.FileLevel)
            {
                case 0:
                    fileLevel = LogEventLevel.Verbose;
                    FneLogLevel = FneLogLevel.DEBUG;
                    break;
                case 1:
                    fileLevel = LogEventLevel.Debug;
                    FneLogLevel = FneLogLevel.DEBUG;
                    break;
                case 2:
                case 3:
                default:
                    fileLevel = LogEventLevel.Information;
                    FneLogLevel = FneLogLevel.INFO;
                    break;
                case 4:
                    fileLevel = LogEventLevel.Warning;
                    FneLogLevel = FneLogLevel.WARNING;
                    break;
                case 5:
                    fileLevel = LogEventLevel.Error;
                    FneLogLevel = FneLogLevel.ERROR;
                    break;
                case 6:
                    fileLevel = LogEventLevel.Fatal;
                    FneLogLevel = FneLogLevel.FATAL;
                    break;
            }
            logConfig.WriteTo.File(
                Path.Combine(new string[] { config.Log.FilePath, config.Log.FileRoot + "-.log" }),
                fileLevel,
                logTemplate,
                rollingInterval: RollingInterval.Day);

            // Display Logging Config
            LogEventLevel dispLevel = LogEventLevel.Information;
            switch (config.Log.DisplayLevel)
            {
                case 0:
                    dispLevel = LogEventLevel.Verbose;
                    FneLogLevel = FneLogLevel.DEBUG;
                    break;
                case 1:
                    dispLevel = LogEventLevel.Debug;
                    FneLogLevel = FneLogLevel.DEBUG;
                    break;
                case 2:
                case 3:
                default:
                    dispLevel = LogEventLevel.Information;
                    FneLogLevel = FneLogLevel.INFO;
                    break;
                case 4:
                    dispLevel = LogEventLevel.Warning;
                    FneLogLevel = FneLogLevel.WARNING;
                    break;
                case 5:
                    dispLevel = LogEventLevel.Error;
                    FneLogLevel = FneLogLevel.ERROR;
                    break;
                case 6:
                    dispLevel = LogEventLevel.Fatal;
                    FneLogLevel = FneLogLevel.FATAL;
                    break;
            }
            logConfig.WriteTo.Console(dispLevel, logTemplate);

            // Initialize Logger
            Log.Logger = logConfig.CreateLogger();
            Log.Logger.Information($"{SWVersionLong}");
            Log.Logger.Information(AssemblyVersion._COPYRIGHT);

            // Start things up
            try
            {
                Log.Logger.Information("[RC2-DVM] Starting up RC2-DVM services");

                // Load Crypto
                keyContainer = new KeyContainer();
                if (!string.IsNullOrEmpty(config.Encryption.KeyFile))
                {
                    string keyFilePath = config.Encryption.KeyFile;
                    if (string.Equals(Path.GetExtension(keyFilePath), ".ekc", StringComparison.OrdinalIgnoreCase))
                    {
                        // Encrypted KFDEKC/KFDtool container. If this fails we can still get keys from FNE key requests
                        Log.Logger.Information("[RC2-DVM] Loading EKC container {file:l}", keyFilePath);
                        try
                        {
                            if (!File.Exists(keyFilePath))
                                throw new FileNotFoundException("The configured EKC container was not found.");

                            string? password = EkcPasswordProvider.Resolve(config.Encryption, keyFilePath);
                            if (password == null)
                                throw new InvalidOperationException("No EKC password available (password file, systemd credential, environment variable or prompt).");

                            keyContainer.LoadEkc(keyFilePath, password);
                            Log.Logger.Information("    Loaded {keys} EKC traffic keys; skipped {skipped} keys", keyContainer.Count, keyContainer.EkcSkippedKeys);
                        }
                        catch (OperationCanceledException)
                        {
                            // Ctrl+C at the password prompt
                            Log.Logger.Information("[RC2-DVM] EKC password prompt canceled, exiting");
                            Environment.Exit(0);
                        }
                        catch (Exception ex)
                        {
                            // Deliberately not logging the exception itself, parser/decryption errors can carry sensitive text
                            Log.Logger.Error("[RC2-DVM] Local keys were not loaded from {file:l}: {reason:l}", keyFilePath,
                                ex is InvalidDataException || ex is FileNotFoundException || ex is InvalidOperationException || ex is System.Security.Cryptography.CryptographicException
                                    ? ex.Message : "check the configured path and verify the container in KFDEKC");
                        }
                    }
                    else
                    {
                        // Legacy plaintext YAML key file
                        Log.Logger.Warning("[RC2-DVM] Loading plaintext key file {file:l}. This is deprecated, use an encrypted .ekc container", keyFilePath);
                        IDeserializer keyDeserializer = new DeserializerBuilder()
                            .WithNamingConvention(CamelCaseNamingConvention.Instance)
                            .IgnoreUnmatchedProperties()
                            .Build();
                        keyContainer = keyDeserializer.Deserialize<KeyContainer>(File.ReadAllText(keyFilePath));

                        if (keyContainer.Keys.Count > 0)
                        {
                            Log.Logger.Information("    Loaded {keys} keys from local keyfile", keyContainer.Keys.Count);
                            keyContainer.Keys.ForEach((key) =>
                            {
                                Log.Logger.Information("        {algo:l} (0x{algoId:X2}) Key ID 0x{keyId:X4}", Enum.GetName(typeof(Algorithm), key.AlgId), key.AlgId, key.KeyId);
                            });
                        }
                    }
                }

                // Instantiate FNE system
                Log.Logger.Information("[RC2-DVM] Starting FNE system");

                fneSystem = new PeerSystem();
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                fneSystem.StartListeningAsync();
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                fneSystem.Start();

                // Instantiate virtual channels
                Log.Logger.Debug("Creating {0} virtual channels", Configuration.VirtualChannels.Count);
                Configuration.VirtualChannels.ForEach(channel =>
                {
                    VirtualChannels.Add(new VirtualChannel(channel, keyContainer));
                });

                // Start
                Log.Logger.Information("Starting virtual channels");
                VirtualChannels.ForEach(channel =>
                {
                    try
                    {
                        channel.Start();
                    }
                    catch (System.InvalidOperationException ex)
                    {
                        Log.Logger.Error(ex, "Failed to start virtual channel {0:l} on {1}:{2}", channel.Config.Name, channel.Config.ListenAddress, channel.Config.ListenPort);
                        Environment.Exit((int)ERRNO.EBADCONFIG);
                    }
                });

                // Done starting up
                Log.Logger.Information("[RC2-DVM] All processes running");

                // Wait for ctrl+c
                startShutdown.WaitOne();
                
                // Stop virtual channels
                Log.Logger.Information("[RC2-DVM] Stopping virtual channels");
                VirtualChannels.ForEach(channel =>
                {
                    channel.Stop();
                });
                
                // Stop FNE connection
                if (fneSystem.IsStarted)
                {
                    Log.Logger.Information("[RC2-DVM] Stopping FNE system");
                    fneSystem.Stop();
                }

                // Zero any EKC key material
                keyContainer.Dispose();

                Environment.Exit(0);
            }
            catch (System.DllNotFoundException)
            {
                Log.Logger.Error("libvocoder.dll/libvocoder.so not found!");
                Environment.Exit((int)ERRNO.EBADCONFIG);
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "An unhandled exception occurred");
                Environment.Exit((int)ERRNO.EUNHANDLED);
            }
        }
    }
}