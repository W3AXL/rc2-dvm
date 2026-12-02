using fnecore;
using fnecore.P25;
using fnecore.P25.KMM;
using NAudio.Wave;
using Serilog;
using NWaves.Filters.Butterworth;
using System.Timers;
using NWaves.Signals;
using NWaves.Audio;
using NWaves.Operations;
using RadioConsole.Protocol;

namespace rc2_dvm
{
    /// <summary>
    /// Represents a single virtual channel which can be connected to RC2
    /// </summary>
    public partial class VirtualChannel
    {
        /// <summary>
        /// Configuration for this virtual channel
        /// </summary>
        public VirtualChannelConfigObject Config;

        private MBEEncoder encoder;
        private MBEDecoder decoder;

#if WIN32
        private AmbeVocoder extFullRateVocoder;
        private AmbeVocoder extHalfRateVocoder;
#endif

        private NAudio.Wave.WaveFormat waveFormat = new NAudio.Wave.WaveFormat(FneSystemBase.SAMPLE_RATE, FneSystemBase.BITS_PER_SECOND, 1);

        private bool callInProgress = false;

        private SlotStatus[] status;

        private uint txStreamId;

        // Timer to clear RX state on lack of LDUs
        private System.Timers.Timer rxDataTimer;

        // Variables for displaying active source ID
        private bool showingSourceId;
        private uint lastSourceId;
        private System.Timers.Timer sourceIdTimer;

        // The RC2 radio instance for this virtual channel
        private DVMRadio dvmRadio;

        private RxAudioPacer rxPacer;

        // Timer for tracking state of the FNE connection to ensure the radio's status is updated accordingly
        private System.Timers.Timer fneLinkTimer;
        // Whether the FNE link is up
        private bool fneLinkUp = false;
        // Timestamp for audio latency report
        private int audioReportTicks = 0;

        // Local Audio Sidetone
        private WaveOutEvent waveOut;
        private BufferedWaveProvider bufferedWaveProvider;

        // Filters for TX/RX audio 
        private LowPassFilter txAudioFilter;
        private LowPassFilter rxAudioFilter;

        // MBE Tone Detector
        private MBEToneDetector toneDetector;

        // 9 MBE frames per LDU
        const int LDU_SAMPLES_LENGTH = FneSystemBase.MBE_SAMPLES_LENGTH * 9;

        // Sounds
        private short[] toneAtg;

        // Whether the channel is "scanning" (able to receive from any talkgroup)
        public bool Scanning { get; private set; }
        // The channel index we've landed on during scan (null is default state)
        private TalkgroupConfigObject? scanLandedTg = null;
        // Timer for waiting on a channel after it's landed before returning to the selected channel
        private System.Timers.Timer scanHangTimer;

        /// <summary>
        /// State variable to keep track of whether secure is turned on or off
        /// </summary>
        public bool Secure = false;

        /// <summary>
        /// State variable to track if SetupCryptoConfig() has been called for the current call
        /// </summary>
        private bool cryptoConfigured = false;

        /// <summary>
        /// Index of the currently selected talkgroup for this channel
        /// </summary>
        private int currentTgIdx = 0;

        /// <summary>
        /// Timer to trigger an affiliation after a delay
        /// </summary>
        private System.Timers.Timer affHoldoffTimer;

        /// <summary>
        /// Key container opened by program
        /// </summary>
        private KeyContainer keyContainer;

        /// <summary>
        /// Currently loaded encryption keys
        /// </summary>
        private Dictionary<ushort, KeyItem> loadedKeys = [];

        /// <summary>
        /// Currently selected talkgroup for this channel
        /// </summary>
        public TalkgroupConfigObject? CurrentTalkgroup
        {
            get
            {
                return Config.Talkgroups?[currentTgIdx];
            }
        }

        /// <summary>
        /// Whether the virtual channel is currently connected to the console client
        /// </summary>
        public bool Connected
        {
            get
            {
                return dvmRadio.ConsoleReady;
            }
        }

        /// <summary>
        /// The talkgroup currently being transmitted on
        /// </summary>
        private TalkgroupConfigObject? txTalkgroup = null;
        /// <summary>
        /// Returns the currently transmitting talkgroup or the currently selected talkgroup otherwise
        /// </summary>
        private TalkgroupConfigObject TxTalkgroup => txTalkgroup ?? CurrentTalkgroup;

        /// <summary>
        /// The index of the home talkgroup in the talkgroup list
        /// </summary>
        private int homeTalkgroupIndex = -1;

        /// <summary>
        /// A list of calls we're currently ignoring
        /// </summary>
        private List<uint> ignoredStreams = new List<uint>();

        /// <summary>
        /// Creates a new instance of a virtual channel
        /// </summary>
        /// <param name="config"></param>
        public VirtualChannel(VirtualChannelConfigObject config, KeyContainer keyContainer)
        {
            // Store channel configuration
            Config = config;

            // Whether to use external AMBE library
            bool externalAmbe = false;

            // Store encryption settings
            this.keyContainer = keyContainer;

            // Fallback to global audio config if none provided
            if (Config.Audio == null)
            {
                Config.Audio = RC2DVM.Configuration.Audio;
                Log.Logger.Information("({0:l}) using global audio config", Config.Name);
            }

            // Fallback to global talkgroup list if none provided
            if (Config.Talkgroups == null)
            {
                // Ensure we have a global list
                if (RC2DVM.Configuration.Talkgroups == null)
                    throw new Exception($"Virtual channel {Config.Name} has no talkgroups list and no global talkgroup list defined!");
                // Load it
                Config.Talkgroups = RC2DVM.Configuration.Talkgroups;
                Log.Logger.Information("({0:l}) using global talkgroups list", Config.Name);
            }

            // Fallback to global scan config if none provided
            if (Config.Scan == null)
            {
                // Ensure we have a global list
                if (RC2DVM.Configuration.Scan == null)
                    throw new Exception($"Virtual channel {Config.Name} has no scan configuration and no global scan configuration defined!");
                // Load it
                Config.Scan = RC2DVM.Configuration.Scan;
            }

            // Load home talkgroup
            if (Config.HomeTalkgroup != null)
            {
                homeTalkgroupIndex = Config.Talkgroups.FindIndex(tg => tg.Name == Config.HomeTalkgroup);
                if (homeTalkgroupIndex >= 0)
                    currentTgIdx = homeTalkgroupIndex;
                else
                    Log.Logger.Warning("Could not find home talkgroup matching '{0}'", Config.HomeTalkgroup);
            }
            
            // Load sounds
            LoadSounds();

#if WIN32
            // Try to find external AMBE.DLL interop library
            string codeBase = System.AppContext.BaseDirectory;
            UriBuilder uri = new UriBuilder(codeBase);
            string path = Uri.UnescapeDataString(uri.Path);
            string ambePath = Path.Combine(new string[] { Path.GetDirectoryName(path), "AMBE.DLL" });

            Log.Logger.Debug("({0:l}) checking for external vocoder library...", Config.Name);

            if (File.Exists(ambePath))
            { 
                externalAmbe = true;
            }
#endif

            if (externalAmbe)
            {
                Log.Logger.Information("({0:l}) AMBE.DLL found, using external vocoder interop!", Config.Name);
            }
            else
            {
                Log.Logger.Information("({0:l}) Using software MBE vocoder", Config.Name);
            }

            // Instantiate the encoder/decoder pair based on the channel mode
            if (Config.Mode == VocoderMode.P25)
            {
                Log.Logger.Debug("Creating new P25 decoder/encoder");
                if (externalAmbe)
                {
#if WIN32
                    extFullRateVocoder = new AmbeVocoder();
#endif
                }
                else
                {
                    encoder = new MBEEncoder(MBE_MODE.IMBE_88BIT);
                    decoder = new MBEDecoder(MBE_MODE.IMBE_88BIT);
                }
            }
            else
            {
                Log.Logger.Debug("Creating new DMR decoder/encoder");
                if (externalAmbe)
                {
#if WIN32
                    extHalfRateVocoder = new AmbeVocoder(false);
#endif
                }
                else
                {
                    encoder = new MBEEncoder(MBE_MODE.DMR_AMBE);
                    decoder = new MBEDecoder(MBE_MODE.DMR_AMBE);
                }
                
            }

            // Init source ID display stuff
            sourceIdTimer = new System.Timers.Timer(1000);
            sourceIdTimer.Elapsed += sourceIdTimerCallback;
            //sourceIdTimer.Enabled = true;

            // Init rx data timeout timer
            rxDataTimer = new System.Timers.Timer(1000);
            rxDataTimer.Elapsed += rxDataTimeout;

            // Init filters for TX & RX audio
            float high_cutoff = (float)Config.Audio.AudioHighCut / (float)waveFormat.SampleRate;
            txAudioFilter = new LowPassFilter(high_cutoff, 8);
            rxAudioFilter = new LowPassFilter(high_cutoff, 8);

            // Tone detector
            toneDetector = new MBEToneDetector(Config.Audio.TxToneLowerLimit, Config.Audio.TxToneUpperLimit);

            // TX Local Repeat Audio
            if (Config.Audio.TxLocalRepeat)
            {
                waveOut = new WaveOutEvent();
                waveOut.DeviceNumber = 0;
                bufferedWaveProvider = new BufferedWaveProvider(waveFormat) { DiscardOnBufferOverflow = true };
                waveOut.Init(bufferedWaveProvider);
                waveOut.Play();
            }

            // Initialize FNE link state timer
            fneLinkTimer = new System.Timers.Timer(250);
            fneLinkTimer.Elapsed += fneLinkTimerCallback;
            fneLinkTimer.AutoReset = true;

            // Initialize affiliation holdoff timer
            affHoldoffTimer = new System.Timers.Timer(1000);
            affHoldoffTimer.Elapsed += affToCurrentChannel;
            affHoldoffTimer.AutoReset = false;
            if (RC2DVM.Configuration.Network.SendChannelAffiliations)
            {
                affHoldoffTimer.Enabled = true;
            }
            else
            {
                affHoldoffTimer.Enabled = false;
            }

            // Initialize scan hang timer
            scanHangTimer = new System.Timers.Timer(Config.Scan.Hangtime);
            scanHangTimer.Elapsed += scanHangTimerCallback;
            scanHangTimer.Enabled = false;
            scanHangTimer.AutoReset = false;
                
            // initialize slot statuses
            status = new SlotStatus[3];
            status[0] = new SlotStatus();  // DMR Slot 1
            status[1] = new SlotStatus();  // DMR Slot 2
            status[2] = new SlotStatus();  // P25
            
            // Configuration log prints
            Log.Logger.Information("Configured virtual channel {name:l}", Config.Name);
            Log.Logger.Information("    Source ID: {SourceId}", Config.SourceId);
            Log.Logger.Information("    Listening on: {ListenAddress:l}:{ListenPort}", Config.ListenAddress, Config.ListenPort);
            Log.Logger.Information("    Audio Config:");
            Log.Logger.Information("        Audio Lowpass:       {AudioHighCut} Hz", Config.Audio.AudioHighCut);
            Log.Logger.Information("        RX Audio Gain:       {RxAudioGain}", Config.Audio.RxAudioGain);
            Log.Logger.Information("        RX Vocoder Gain:     {RxVocoderGain}", Config.Audio.RxVocoderGain);
            Log.Logger.Information("        RX Vocoder AGC:      {RxVocoderAGC}", Config.Audio.RxVocoderAGC);
            Log.Logger.Information("        TX Audio Gain:       {TxAudioGain}", Config.Audio.TxAudioGain);
            Log.Logger.Information("        TX Vocoder Gain:     {TxVocoderGain}", Config.Audio.TxVocoderGain);
            Log.Logger.Information("        TX Local Repeat:     {TxLocalRepeat}", Config.Audio.TxLocalRepeat);
            Log.Logger.Information("        TX Tone Detection:   {TxToneDetection}", Config.Audio.TxToneDetection);
            if (Config.Audio.TxToneDetection)
            {
                Log.Logger.Information("        TX Tone Valid Range: {TxToneLowerLimit} Hz to {TxToneUpperLimit} Hz", Config.Audio.TxToneLowerLimit, Config.Audio.TxToneUpperLimit);
            }
            Log.Logger.Information("    Mode: {Mode:l}", Config.Mode.ToString());
            // Print ATG info
            if (Config.AnnouncementGroup > 0)
            {
                Log.Logger.Information("    Announcement Group: {ATG:l}", Config.AnnouncementGroup.ToString());
            }
            // Print configured talkgroups
            Log.Logger.Information("    Talkgroups ({TGCount}):", Config.Talkgroups.Count);
            foreach (TalkgroupConfigObject talkgroup in Config.Talkgroups)
            {
                string encStr = "";
                if (talkgroup.AlgId != P25Defines.P25_ALGO_UNENCRYPT && talkgroup.KeyId != 0)
                    encStr = $", {Enum.GetName(typeof(Algorithm), talkgroup.AlgId)} Key ID {talkgroup.KeyId}, {(talkgroup.Strapped ? "STRAPPED" : "SELECTABLE")}";
                if (Config.Mode == VocoderMode.DMR)
                {
                    Log.Logger.Information("      {Scan:l} TGID {DestinationId} TS {Timeslot} ({Name:l}){Enc:l}", talkgroup.Scan ? "S" : " ", talkgroup.DestinationId, talkgroup.Timeslot, talkgroup.Name, encStr);
                }
                else
                {
                    Log.Logger.Information("      {Scan:l} TGID {DestinationId} ({Name:l}){Enc:l}", talkgroup.Scan ? "S" : " ", talkgroup.DestinationId, talkgroup.Name, encStr);
                }    
            }
            // Print Home Talkgroup
            Log.Logger.Information("    Home Talkgroup: {0}", homeTalkgroupIndex >= 0 ? Config.HomeTalkgroup : "None");
            // Print Scan Configuration
            Log.Logger.Information("    Scan Configuration:");
            Log.Logger.Information("        Talkback: {talkback:l}", Config.Scan.Talkback ? "Enabled" : "Disabled");
            Log.Logger.Information("        Hangtime: {hangtime} ms", Config.Scan.Hangtime);

            // Initialize new DVM radio
            dvmRadio = new DVMRadio(
                Config.Name, Config.RxOnly,
                Config.ListenAddress, Config.ListenPort,
                RC2DVM.Configuration.Network.AllowedNetworks,
                Config.Talkgroups, this,
                waveFormat.SampleRate
            );

            // Bind TX audio callback
            dvmRadio.OnTxAudio += HandleTxAudio;

            // Initialize RX audio pacer
            rxPacer = new RxAudioPacer(
                Config.Name,
                (samples, rate) => dvmRadio.SendRxPCM16Samples(samples, rate),
                () => dvmRadio.ConsoleReady && dvmRadio.Status.State is not (RadioState.Disconnected or RadioState.Connecting or RadioState.Disconnecting or RadioState.Error),
                Config.Audio.RxJitterBufferMs
            );

            dvmRadio.Status.ZoneName = Config.Zone;
            dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
        }

        /// <summary>
        /// Callback to alternate between TG name and source ID
        /// </summary>
        /// <param name="source"></param>
        /// <param name="e"></param>
        private void sourceIdTimerCallback(Object source, ElapsedEventArgs e)
        {
            if (showingSourceId)
            {
                // We show either the selected TG name or the scan landed name
                if (scanLandedTg != null)
                    dvmRadio.Status.ChannelName = scanLandedTg.Name;
                else
                    dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
                // Update status
                dvmRadio.RadioStatusCallback();
                showingSourceId = false;
            }
            else
            {
                dvmRadio.Status.ChannelName = $"ID: {lastSourceId}";
                dvmRadio.RadioStatusCallback();
                showingSourceId = true;
            }
        }

        /// <summary>
        /// Function called when the rx data timeout timer is hit, will force-reset the call data on loss of LDUs
        /// </summary>
        /// <param name="source"></param>
        /// <param name="e"></param>
        private void rxDataTimeout(Object source, ElapsedEventArgs e)
        {
            Log.Logger.Warning("({0:l}) RX data timeout, resetting call", Config.Name);
            resetCall();
        }

        /// <summary>
        /// Get the index of the named softkey in the status softkey list
        /// </summary>
        /// <param name="name"></param>
        /// <returns></returns>
        private int getSoftkeyIndex(SoftkeyName name)
        {
            for (int i = 0; i < dvmRadio.Status.Softkeys.Count; i++)
            {
                if (dvmRadio.Status.Softkeys[i].Name == name)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// Start the virtual channel
        /// </summary>
        public void Start()
        {
            // Start radio
            dvmRadio.Start();

            // Start RX audio pacer
            rxPacer.Start();

            // Start FNE link timer
            fneLinkTimer.Start();

            // Preload every key the local container has for this channel's talkgroups, so encrypted calls on any of them (including
            // scanned ones) can be decrypted without having to be selected first
            foreach (TalkgroupConfigObject tg in Config.Talkgroups)
            {
                if (tg.KeyId != 0)
                    EnsureKeyLoaded(tg.KeyId, tg.AlgId);
            }

            // Anything the home channel still needs has to come from the FNE
            if (CurrentTalkgroup.KeyId != 0 && !loadedKeys.ContainsKey(CurrentTalkgroup.KeyId))
                RequestKey(CurrentTalkgroup.AlgId, CurrentTalkgroup.KeyId);
        }

        /// <summary>
        /// Stop the virtual channel
        /// </summary>
        public void Stop()
        {
            // Stop transmitting if we are
            if (IsTransmitting()) StopTransmit();
            // Stop FNE link timer
            fneLinkTimer.Stop();
            // Stop RX audio pacer
            rxPacer.Stop();
            // Stop radio
            dvmRadio.Stop();
        }

        /// <summary>
        /// Increment the currently selected talkgroup index
        /// </summary>
        /// <returns>true if successful, else false</returns>
        public bool ChannelUp()
        {
            // Stop transmit
            if (dvmRadio.Status.State == RadioState.Transmitting)
            {
                StopTransmit();
            }
            // End Stop
            if (currentTgIdx >= Config.Talkgroups.Count - 1)
            {
                return false;
            }
            else
            {
                // Increment channel
                currentTgIdx++;
                // Update Status
                dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
                // Reset any active calls
                rxPacer.Clear();
                resetCall();
                // Restart affiliation timer
                resetAffTimer();
                // Send status update
                dvmRadio.RadioStatusCallback();
                // Log
                Log.Logger.Debug("({0:l}) Selected TG {1:l} ({2})", Config.Name, CurrentTalkgroup.Name, CurrentTalkgroup.DestinationId);
                // Return channel setup success
                cryptoConfigured = false;
                return SetupChannelCrypto();
            }
        }

        /// <summary>
        /// Decrement the currently selected talkgroup index
        /// </summary>
        /// <returns>true if successful, else false</returns>
        public bool ChannelDown()
        {
            // Stop transmit
            if (dvmRadio.Status.State == RadioState.Transmitting)
            {
                StopTransmit();
            }
            // End Stop
            if (currentTgIdx > 0)
            {
                // Decrement channel
                currentTgIdx--;
                // Update Status
                dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
                // Reset any active calls
                rxPacer.Clear();
                resetCall();
                // Restart affiliation timer
                resetAffTimer();
                // Log
                Log.Logger.Debug("({0:l}) Selected TG {1:l} ({2})", Config.Name, CurrentTalkgroup.Name, CurrentTalkgroup.DestinationId);
                // Return channel setup success
                cryptoConfigured = false;
                return SetupChannelCrypto();
            }
            else { return false; }
        }

        /// <summary>
        /// Goto the specified channel index
        /// </summary>
        /// <param name="index"></param>
        /// <returns></returns>
        public bool ChannelIndex(int index)
        {
            // Stop transmit
            if (dvmRadio.Status.State == RadioState.Transmitting)
                StopTransmit();

            // Ensure index is in range
            if (index < 0 || index >= Config.Talkgroups.Count)
            {
                Log.Logger.Error("({0:l}) Cannot goto talkgroup index {0}, out of range!", index);
                return false;
            }

            // Goto Channel
            currentTgIdx = index;
            // Update Status
            dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
            // Reset any call
            rxPacer.Clear();
            resetCall();
            // Restart aff timer
            resetAffTimer();
            // Log
            Log.Logger.Debug("({0:l}) Selected TG {1:l} ({2})", Config.Name, CurrentTalkgroup.Name, CurrentTalkgroup.DestinationId);
            // Return setup success
            cryptoConfigured = false;
            return SetupChannelCrypto();
        }

        /// <summary>
        /// Callback when a new channel is selected (handles configuration of encryption, etc)
        /// </summary>
        public bool SetupChannelCrypto()
        {
            // By default, our channel state will be unencrypted until we properly configure everything
            dvmRadio.Status.Secure = false;
            // Update softkey
            dvmRadio.Status.Softkeys[getSoftkeyIndex(SoftkeyName.SoftkeySec)].State = SoftkeyState.SoftkeyOff;

            // Determine which TG we should be configuring for (scan TG or selected TG)
            TalkgroupConfigObject tg = CurrentTalkgroup;
            if (scanLandedTg != null)
            {
                tg = scanLandedTg;
                Log.Logger.Debug("({0:l}) configuring crypto for scan landed TG {TG:l} ({tgid})", Config.Name, tg.Name, tg.DestinationId);
            }
            else
            {
                Log.Logger.Debug("({0:l}) configuring crypto for selected TG {TG:l} ({tgid})", Config.Name, tg.Name, tg.DestinationId);
            }

            // If we haven't configured crypto, do it now
            if (!cryptoConfigured)
            {
                // Setup crypto if required
                if (tg.AlgId != P25Defines.P25_ALGO_UNENCRYPT)
                {
                    // Check for proper config
                    if (tg.KeyId == 0)
                    {
                        Log.Logger.Error("({0:l}) KEYFAIL: TG {TG:l} ({TGID}) is configured for encryption but has Key ID 0", Config.Name, tg.Name, tg.DestinationId);
                        return false;
                    }
                    // Log Print
                    Log.Logger.Debug("({0:l}) Loading key for TG {tg:l} ({tgid}): {alg:l} KID 0x{kid:X4}", Config.Name, tg.Name, tg.DestinationId, Enum.GetName((Algorithm)tg.AlgId), tg.KeyId);
                    // Load key if not already loaded
                    if (!loadedKeys.ContainsKey(tg.KeyId))
                    {
                        if (EnsureKeyLoaded(tg.KeyId, tg.AlgId))
                        {
                            Log.Logger.Debug("({0:l}) KID 0x{KeyId:X4} available from local key container", Config.Name, tg.KeyId);
                        }
                        // If we couldn't find it locally, request it from the master and return false (will ignore this call)
                        else
                        {
                            Log.Logger.Warning("({0:l}) KID 0x{keyId:X4} not found in local keyfile, requesting from FNE", Config.Name, tg.KeyId);
                            RequestKey(tg.AlgId, tg.KeyId);
                            return false;
                        }
                    }
                }
                else
                {
                    Log.Logger.Debug("({0:l}) clear channel, crypto configuration skipped", Config.Name);
                }
            }
            else
            {
                Log.Logger.Debug("({0:l}) Crypto already configured for TG {1:l} KID {2}", Config.Name, tg.Name, tg.KeyId);
            }
            

            // If everything above succeeded and we're strapped or selected secure, update the softkey & state
            if (tg.Strapped || Secure)
            {
                // Update status
                dvmRadio.Status.Secure = true;
                // Update softkey
                dvmRadio.Status.Softkeys[getSoftkeyIndex(SoftkeyName.SoftkeySec)].State = SoftkeyState.SoftkeyOn;
            }

            // Send a status update
            dvmRadio.RadioStatusCallback();

            // Return true if nothing failed
            cryptoConfigured = true;
            return true;
        }

        /// <summary>
        /// Request an encryption key from the FNE, and verify a response is received and a key is properly loaded
        /// </summary>
        /// <param name="algId"></param>
        /// <param name="keyId"></param>
        private void RequestKey(byte algId, ushort keyId)
        {
            // Get the RID to use
            uint rid = RC2DVM.Configuration.Network.KeyRequestSrcId ?? Config.SourceId;
            // Log
            Log.Logger.Information("({0:l}) Requesting KID 0x{keyId:X4} (AlgId 0x{algId:X2}) from FNE as RID {rid}", Config.Name, keyId, algId, rid);
            // Send the request
            RC2DVM.fneSystem.peer.SendMasterKeyRequest(algId, keyId, rid);

            // Start a task that verifies the key was loaded
            System.Threading.Tasks.Task.Delay(5000).ContinueWith(_ =>
            {
                try
                {
                    if (!loadedKeys.ContainsKey(keyId))
                        Log.Logger.Warning("({0:l}) No key response from FNE for KID 0x{keyId:X4} after 5000ms", Config.Name, keyId);
                }
                catch (Exception ex)
                {
                    Log.Logger.Error(ex, "({0:l}) Key request watchdog failed", Config.Name);
                }
            });
        }

        /// <summary>
        /// Make sure a key is in the local keystore, loading it from the local key container (EKC or YAML) if needed
        /// </summary>
        /// <param name="algId">algorithm ID the key should have, 0 to match on key ID alone</param>
        /// <returns>true if the key is loaded</returns>
        private bool EnsureKeyLoaded(ushort keyId, byte algId = 0)
        {
            if (loadedKeys.ContainsKey(keyId))
                return true;

            KeyItem? key = keyContainer.GetKeyById(keyId, algId);
            if (key == null)
                return false;

            loadedKeys[key.KeyId] = key;
            Log.Logger.Information("({0:l}) Loaded KID 0x{KeyId:X4} (AlgId 0x{Algo:X2}) from local key container", Config.Name, key.KeyId, key.KeyFormat);
            return true;
        }

        /// <summary>
        /// Handler for FNE key response
        /// </summary>
        /// <param name="e"></param>
        public void KeyResponseReceived(KeyResponseEvent e)
        {
            // Ensure we got keys
            if (e.KmmKey?.KeysetItem?.Keys == null)
            {
                Log.Logger.Warning("({0:l}) Empty key response received from FNE KMM", Config.Name);
            }
            // Add any received keys to the local keystore, unless they already exist
            foreach(KeyItem key in e.KmmKey.KeysetItem.Keys)
            {
                if (!loadedKeys.ContainsKey(key.KeyId))
                {
                    loadedKeys[key.KeyId] = key;
                    Log.Logger.Information("({0:l}) Loaded Key ID 0x{KeyID:X4} ({Algo}) from FNE KMM into local keystore", Config.Name, key.KeyId, Enum.GetName(typeof(Algorithm), key.KeyFormat));
                }
            }
            // Check if we need to configure crypto for this key
            TalkgroupConfigObject tg = scanLandedTg ?? CurrentTalkgroup;
            if (tg?.KeyId != 0 && loadedKeys.ContainsKey(tg.KeyId) && !cryptoConfigured)
                SetupChannelCrypto();
        }

        /// <summary>
        /// Callback for affiliation holdoff timer to send the group affiliation for the currently selected talkgroup
        /// </summary>
        /// <param name="source"></param>
        /// <param name="e"></param>
        private void affToCurrentChannel(Object source, ElapsedEventArgs e)
        {
            Log.Logger.Information("({0:l}) Sending GRP AFF for TG {tg} ({tgid})", Config.Name, CurrentTalkgroup.Name, CurrentTalkgroup.DestinationId);
            RC2DVM.fneSystem.peer.SendMasterGroupAffiliation(Config.SourceId, CurrentTalkgroup.DestinationId);
        }

        /// <summary>
        /// Resets and restarts the affiliation holdoff timer
        /// </summary>
        private void resetAffTimer()
        {
            if (RC2DVM.Configuration.Network.SendChannelAffiliations)
            {
                Log.Logger.Debug("({0:l}) Restarting affiliation holdoff timer", Config.Name);
                affHoldoffTimer.Stop();
                affHoldoffTimer.Start();
            }
        }

        /// <summary>
        /// Whether the link to the FNE is up, logged in, and running
        /// </summary>
        private bool FneLinkUp
        {
            get
            {
                return RC2DVM.fneSystem?.peer?.Information?.State == fnecore.ConnectionState.RUNNING;
            }
        }

        /// <summary>
        /// Returns the radio state based on the FNE's current connection status
        /// </summary>
        private RadioState IdleState
        {
            get
            {
                return FneLinkUp ? RadioState.Idle : RadioState.Connecting;
            }
        }

        /// <summary>
        /// Periodic callback to check FNE connection status and update status variables appropriately
        /// </summary>
        /// <param name="source"></param>
        /// <param name="e"></param>
        private void fneLinkTimerCallback(Object? source,  ElapsedEventArgs e)
        {
            try
            {
                UpdateFneLinkState();

                if (Config.AudioLatencyReports && ++audioReportTicks >= 240)
                {
                    audioReportTicks = 0;
                    RxAudioPacer.PacerStats stats = rxPacer.GetStats(true);
                    Log.Logger.Debug("({0:l}) RX pacer (last 60 s): queue {1} ms (peak {2} ms), {3} underruns, {4} ms dropped on overflow, {5} frames ({6} silence)",
                        Config.Name, stats.QueueMs, stats.PeakQueueMs, stats.Underruns, stats.OverflowMs, stats.FramesEmitted, stats.SilenceFrames);
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "({0:l}) Error updating FNE link state", Config.Name);
            }
        }

        /// <summary>
        /// Handle FNE link state transitions
        /// </summary>
        private void UpdateFneLinkState()
        {
            bool up = FneLinkUp;
            if (up == fneLinkUp)
                return;
            fneLinkUp = up;

            if (up)
            {
                Log.Logger.Information("({0:l}) FNE link is up", Config.Name);
                // update radio state
                if (dvmRadio.Status.State == RadioState.Connecting)
                {
                    dvmRadio.Status.State = RadioState.Idle;
                    dvmRadio.RadioStatusCallback();
                }
                // Check if we need to request keys
                TalkgroupConfigObject? tg = CurrentTalkgroup;
                if (tg != null && tg.KeyId != 0 && !loadedKeys.ContainsKey(tg.KeyId))
                {
                    Log.Logger.Debug("({0:l}) FNE link up, requesting missing KID 0x{keyId:X4}", Config.Name, tg.KeyId);
                    RequestKey(tg.AlgId, tg.KeyId);
                }
            }
            else
            {
                Log.Logger.Warning("({0:l}) FNE link is down", Config.Name);
                // If we were transmitting, try to finish properly so we don't hang the TG
                if (IsTransmitting())
                    StopTransmit();
                // Clear out the call data
                rxPacer.Clear();
                resetCall();
            }
        }

        /// <summary>
        /// Resets current call data
        /// </summary>
        private void resetCall()
        {
            // Stop source ID callback
            sourceIdTimer.Stop();
            // Update channel name based on whether it's a landed scan channel or not
            if (scanLandedTg != null)
                dvmRadio.Status.ChannelName = scanLandedTg.Name;
            else
                dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
            // Stop rx data timeout timer
            rxDataTimer.Stop();
            // Reset P25 counter (inside tx lock just in case)
            lock (txLock)
            {
                p25N = 0;
            }
            // Update status (IdleState will return either Idle or connecting depending on the current FNE link status)
            dvmRadio.Status.State = IdleState;
            // Indicate end of stream to pacer
            rxPacer.EndOfStream();
            // Reset flags
            callInProgress = false;
            // Reset encryption
            callAlgoId = P25Defines.P25_ALGO_UNENCRYPT;
            FneUtils.Memset(callMi, 0x00, P25Defines.P25_MI_LENGTH);
            // Send status
            dvmRadio.RadioStatusCallback();
            // Log
            Log.Logger.Debug("({0:l}) reset call states", Config.Name);
        }

        /// <summary>
        /// Callback fired when the scan hang timer elapses
        /// </summary>
        private void scanHangTimerCallback(Object source, ElapsedEventArgs e)
        {
            // Debug
            Log.Logger.Debug("({0:l}) Scan hang timer expiration, reverting to seleted talkgroup", Config.Name);
            // Stop the hang timer
            scanHangTimer.Stop();
            // Reset the landed tg
            scanLandedTg = null;
            // Reset the crypto indicator appropriately
            cryptoConfigured = false;
            SetupChannelCrypto();
            // Reset the channel text & update status
            dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
            dvmRadio.RadioStatusCallback();
        }

        /// <summary>
        /// Return whether or not the virtual channel is configured for the specified talkgroup/timeslot
        /// </summary>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        /// <returns></returns>
        public bool IsTalkgroupSelected(VocoderMode mode, uint tgid, uint slot = 1)
        {
            if (Config.Mode == VocoderMode.DMR)
            {
                if (mode == VocoderMode.P25) { return false; }
                if (tgid == CurrentTalkgroup.DestinationId && slot == CurrentTalkgroup.Timeslot) { return true; }
            }
            else
            {
                if (mode == VocoderMode.DMR) { return false; }
                if (tgid == CurrentTalkgroup.DestinationId) {  return true; } 
            }
            return false;
        }

        /// <summary>
        /// Returns true if this virtual channel has the specified mode/talkgroup/timeslot configured in its list
        /// </summary>
        /// <param name="mode"></param>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        /// <returns></returns>
        public bool HasTalkgroupConfigured(VocoderMode mode, uint tgid, uint slot = 1)
        {
            if (mode != Config.Mode) { return false; }

            if (Config.Mode == VocoderMode.DMR)
            {
                int idx = Config.Talkgroups.FindIndex(tg => tg.DestinationId == tgid && tg.Timeslot == slot);
                return idx >= 0;
            }
            else
            {
                int idx = Config.Talkgroups.FindIndex(tg => tg.DestinationId == tgid);
                return idx >= 0;
            }
        }

        /// <summary>
        /// Returns whether the given talkgroup is in the channel's scanlist
        /// </summary>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        public bool HasTgInScanlist(VocoderMode mode, uint tgid, uint slot = 1)
        {
            if (mode != Config.Mode) { return false; }

            if (Config.Mode == VocoderMode.DMR)
            {
                return Config.Talkgroups?.Any(tg => tg.DestinationId == tgid && tg.Timeslot == slot && tg.Scan == true) ?? false;
            }
            else
            {
                return Config.Talkgroups?.Any(tg => tg.DestinationId == tgid && tg.Scan == true) ?? false;
            }
        }

        /// <summary>
        /// Returns whether the given talkgroup is currently nuisance deleted
        /// </summary>
        /// <param name="mode"></param>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        /// <returns></returns>

        public bool IsTgNuisanceDeleted(VocoderMode mode, uint tgid, uint slot = 1)
        {
            if (mode != Config.Mode) { return false; }

            if (Config.Mode == VocoderMode.DMR)
            {
                return Config.Talkgroups?.Any(tg => tg.DestinationId == tgid && tg.Timeslot == slot && tg.NuisanceDeleted == true) ?? false;
            }
            else
            {
                return Config.Talkgroups?.Any(tg => tg.DestinationId == tgid && tg.NuisanceDeleted == true) ?? false;
            }
        }

        /// <summary>
        /// Initiate transmit to the system
        /// </summary>
        /// <returns>True if granted, false if not</returns>
        public bool StartTransmit()
        {
            // Ensure the FNE is up
            if (!FneLinkUp)
            {
                Log.Logger.Warning("({0:l}) Cannot transmit, FNE link is down", Config.Name);
                return false;
            }

            // By default, the talkgroup we're going to transmit on is the currently selected talkgroup
            txTalkgroup = CurrentTalkgroup;

            // This checks if we're scanning and landed on a channel
            if (Scanning && scanLandedTg != null)
            {
                // If talkback is enabled, we want to transmit on the landed channel
                if (Config.Scan.Talkback)
                {
                    txTalkgroup = scanLandedTg;
                    Log.Logger.Debug("({0:l}) Scan talkback enabled, transmitting on landed talkgroup {tg} ({id})", Config.Name, txTalkgroup.Name, txTalkgroup.DestinationId);
                }
                // Otherwise we reset the landed channel to none & reset the channel name
                else
                {
                    scanLandedTg = null;
                    dvmRadio.Status.ChannelName = txTalkgroup.Name;
                    Log.Logger.Debug("({0:l}) Scan talkback disabled, reverting to selected talkgroup {tg} ({id})", Config.Name, txTalkgroup.Name, txTalkgroup.DestinationId);
                }
                // Either way, we stop the scan hang timer for the duration of the TX
                Log.Logger.Debug("({0:l}) TX starting, scan hang timer stopped", Config.Name);
                scanHangTimer.Stop();
            }

            // Check if talkgroup is active and return false if true
            if (RC2DVM.fneSystem.IsTalkgroupActive(txTalkgroup.DestinationId, txTalkgroup.Timeslot))
            {
                Log.Logger.Debug("({0:l}) Cannot transmit on TG {1} ({2}), call in progress", Config.Name, txTalkgroup.Name, txTalkgroup.DestinationId);
                return false;
            }
            // "Grab" the talkgroup, we only want to setup crypto if the call isn't already in our list so check if it gets added by checking true here
            if (RC2DVM.fneSystem.AddOrUpdateActiveTalkgroup(txTalkgroup.DestinationId, txTalkgroup.Timeslot))
            {
                // Setup Crypto
                if (txTalkgroup.KeyId != 0 && (Secure || txTalkgroup.Strapped))
                {
                    // Ensure key is loaded
                    if (!loadedKeys.ContainsKey(txTalkgroup.KeyId))
                    {
                        Log.Logger.Error("({0:l}) KEYFAIL: Key ID 0x{KeyId:X4} not loaded, cannot TX encrypted", Config.Name, txTalkgroup.KeyId);
                        RC2DVM.fneSystem.RemoveActiveTalkgroup(txTalkgroup.DestinationId, txTalkgroup.Timeslot);
                        return false;
                    }
                    crypto.SetKey(txTalkgroup.KeyId, txTalkgroup.AlgId, loadedKeys[txTalkgroup.KeyId].GetKey());
                    Log.Logger.Information("({0:l}) Start ENC TX on TG {1} ({2})", Config.Name, txTalkgroup.Name, txTalkgroup.DestinationId);
                }
                else
                {
                    crypto.SetKey(txTalkgroup.KeyId, P25Defines.P25_ALGO_UNENCRYPT, new byte[7]);
                    Log.Logger.Information("({0:l}) Start TX on TG {1} ({2})", Config.Name, txTalkgroup.Name, txTalkgroup.DestinationId);
                }

                // Clear out our tone tracking variables
                toneDetector.Reset();

                // Get new stream ID
                txStreamId = RC2DVM.fneSystem.NewStreamId();
                // Send Grant Demand if enabled
                if (Config.TxGrantDemands)
                {
                    // Send the grant demand
                    P25TDUHelper(Config.SourceId, txTalkgroup.DestinationId, true);
                }
                // Update status to transmitting
                dvmRadio.Status.State = RadioState.Transmitting;
                dvmRadio.RadioStatusCallback();

                return true;
            } else
            {
                return false;
            }
        }

        /// <summary>
        /// Stop transmitting to the system
        /// </summary>
        /// <returns></returns>
        public bool StopTransmit()
        {
            // Do nothing if we're not transmitting
            if (dvmRadio.Status.State != RadioState.Transmitting)
            {
                return false;
            }
            // Catch a null tx talkgroup (shouldn't happen)
            if (txTalkgroup == null)
            {
                Log.Logger.Error("({0:l}) Cannot stop TX, txTalkgroup is null!");
                return false;
            }
            // Log
            Log.Logger.Information("({0:l}) Stop TX on TG {1} ({2})", Config.Name, txTalkgroup.Name, txTalkgroup.DestinationId);
            // Send TDU via helper
            P25TDUHelper(Config.SourceId, txTalkgroup.DestinationId, false);
            // Reset call
            resetCall();
            // Restart the scan hang timer if Scanning
            if (Scanning)
            {
                Log.Logger.Debug("({0:l}) Transmit done, restarting scan hang timer", Config.Name);
                scanHangTimer.Stop();
                scanHangTimer.Start();
            }
            // Update radio status
            dvmRadio.Status.State = IdleState;
            dvmRadio.RadioStatusCallback();
            // Remove active TG
            return RC2DVM.fneSystem.RemoveActiveTalkgroup(txTalkgroup.DestinationId, txTalkgroup.Timeslot);
        }

        /// <summary>
        /// Returns whether the virtual channel is currently transmitting
        /// </summary>
        /// <returns></returns>
        public bool IsTransmitting()
        {
            if (dvmRadio.Status.State == RadioState.Transmitting) { return true; } else { return false; }
        }

        /// <summary>
        /// Returns whether the virtual channel is currently receiving
        /// </summary>
        /// <returns></returns>
        public bool IsReceiving()
        {
            if (dvmRadio.Status.State == RadioState.Receiving) { return true; } else { return false; }
        }

        /// <summary>
        /// Handler for TX audio samples coming from RC2 console
        /// </summary>
        /// <param name="pcm16Samples"></param>
        /// <param name="sampleRate"></param>
        public void HandleTxAudio(short[] pcm16Samples, int sampleRate)
        {
            // Ensure samplerate is correct
            if (sampleRate != FneSystemBase.SAMPLE_RATE)
            {
                Log.Logger.Error("Got invalid TX audio sample rate from console: {consoleRate} != {p25rate}", sampleRate, FneSystemBase.SAMPLE_RATE);
                return;
            }

            // Ignore if we're not transmitting
            if (dvmRadio.Status.State != RadioState.Transmitting)
            {
                return;
            }
            else try
            {
                // Debug: play samples
                //byte[] pcm = new byte[pcm16Samples.Length * 2];
                //Buffer.BlockCopy(pcm16Samples, 0, pcm, 0, pcm.Length);
                //bufferedWaveProvider.AddSamples(pcm, 0, pcm.Length);

                // Send to the appropriate encoder
                if (Config.Mode == VocoderMode.P25)
                {
                    // Send to the current TX talkgroup
                    P25EncodeAudioFrame(pcm16Samples, Config.SourceId, TxTalkgroup.DestinationId);
                }
                else if (Config.Mode == VocoderMode.DMR)
                {
                    // TODO: rework this function
                    //DMREncodeAudioFrame(Config.SourceId, CurrentTalkgroup.DestinationId, (byte)CurrentTalkgroup.Timeslot, pcm16Samples);
                }
            }
            catch (Exception ex) { Log.Logger.Error(ex, "({0:l}) Failed to encode TX audio", Config.Name); }
        }

        private void LoadSounds()
        {
            Log.Logger.Debug("({0:l}) Loading sounds for virtual channel", Config.Name);

            // Load ATG tone
            WaveFile atgTone = new WaveFile(rc2_dvm.Properties.Resources.sndAtgTone);
            DiscreteSignal atgSignal = atgTone.Signals[0] * 0.25f; // -6 dB

            // Resample if needed
            if (atgSignal.SamplingRate != waveFormat.SampleRate)
            {
                Resampler resampler = new Resampler();
                DiscreteSignal temp = resampler.Resample(atgSignal, waveFormat.SampleRate);
                atgSignal = temp;
            }

            // Optional silence at the start of the ATG tone to account for the console's unmute delay
            if (Config.Audio.AtgToneSilenceMs > 0)
                atgSignal = atgSignal.Delay(Config.Audio.AtgToneSilenceMs * (waveFormat.SampleRate / 1000));

            // Calculate padded length to neatly align with a 9-MBE frame LDU
            int paddedLength = (int)Math.Ceiling((double)atgSignal.Samples.Length / LDU_SAMPLES_LENGTH) * LDU_SAMPLES_LENGTH;

            // Pad the signal
            atgSignal = atgSignal.Delay(paddedLength - atgSignal.Samples.Length);
            //Log.Logger.Debug("Padded ATG tone to {0} samples", paddedLength);

            // Load the final samples into memory
            toneAtg = Utils.FloatToPcm(atgSignal.Samples);
        }

        /// <summary>
        /// Start the ATG tone playing and return the number of P25 MBE frames to skip
        /// </summary>
        /// <returns></returns>
        public int PlayAtgTone()
        {
            // Skip if not loaded
            if (toneAtg == null) { return 0; }
            // Calculate the number of MBE frames to skip
            int skipFrames = toneAtg.Length / LDU_SAMPLES_LENGTH;
            // Debug print
            Log.Logger.Debug("({0:l}) Sending ATG tone to Radio ({0} samples / {1} LDU frames)", Config.Name, toneAtg.Length, skipFrames);
            // Send audio
            rxPacer.Enqueue(toneAtg);
            // Return
            return skipFrames;
        }

        /// <summary>
        /// Goto the configured home channel, or return false if home channel not configured
        /// </summary>
        /// <returns></returns>
        public bool GoHome()
        {
            // Return false if not configured
            if (homeTalkgroupIndex < 0) { return false; }
            // Goto channel if configured
            return ChannelIndex(homeTalkgroupIndex);
        }

        /// <summary>
        /// Reset all nuisance-deleted talkgroups in the channel
        /// </summary>
        private void resetNuisanceDeletions()
        {
            Log.Logger.Information("({0:l}) resetting nuisance deletions", Config.Name);
            Config.Talkgroups.ForEach(tg =>
            {
                tg.NuisanceDeleted = false;
            });
        }

        /// <summary>
        /// Toggle the scan state of the virtual channel
        /// </summary>
        public bool ToggleScan()
        {
            if (Scanning)
            {
                Scanning = false;
                Log.Logger.Debug("({0:l}) Scan disabled, stopping hang timer", Config.Name);
                scanHangTimer.Stop();
                scanLandedTg = null;
                // Reset nuisance
                resetNuisanceDeletions();
                // Update radio state
                dvmRadio.Status.ScanState = ScanState.NotScanning;
                // Stop the ID callback
                sourceIdTimer.Stop();
                // Revert to the currently selected TG name
                dvmRadio.Status.ChannelName = CurrentTalkgroup.Name;
                // Update softkey
                dvmRadio.Status.Softkeys[getSoftkeyIndex(SoftkeyName.SoftkeyScan)].State = SoftkeyState.SoftkeyOff;
            }
            else
            {
                Scanning = true;
                Log.Logger.Debug("({0:l}) Scan enabled", Config.Name);
                // Update radio state
                dvmRadio.Status.ScanState = ScanState.Scanning;
                // Update softkey
                dvmRadio.Status.Softkeys[getSoftkeyIndex(SoftkeyName.SoftkeyScan)].State = SoftkeyState.SoftkeyOn;
            }
            // Status update
            dvmRadio.RadioStatusCallback();
            // Always return true for now (TODO: Return false for invalid scan configurations)
            return true;
        }

        /// <summary>
        /// Nuisance delete button handler
        /// </summary>
        /// <returns></returns>
        public bool NuisanceDelete()
        {
            // Do nothing if we're not scanning
            if (!Scanning)
            {
                Log.Logger.Warning("({0:l}) Channel not scanning, cannot nuisance delete", Config.Name);
                return false;
            }
            // Do nothing if we're not landed on a scanned channel
            if (scanLandedTg == null)
            {
                Log.Logger.Warning("({0:l}) Scan not landed, cannot nuisance delete", Config.Name);
                return false;
            }
            // Find the scanned talkgroup in our config list
            int tgIdx = Config.Talkgroups.FindIndex(tg => tg.DestinationId == scanLandedTg.DestinationId && tg.Timeslot == scanLandedTg.Timeslot);
            // Sanity check
            if (tgIdx == -1)
            {
                Log.Logger.Error("({0:l}) Failed to lookup TGID {tgid} TS {ts} in talkgroup list!", Config.Name, scanLandedTg.DestinationId, scanLandedTg.Timeslot);
                return false;
            }
            // Nuisance delete
            Config.Talkgroups[tgIdx].NuisanceDeleted = true;
            // Revert scan status vars
            scanHangTimer.Stop();
            scanLandedTg = null;
            // Reset all call parameters
            rxPacer.Clear();
            resetCall();
            // Return true if everything was okay
            return true;
        }

        /// <summary>
        /// Returns true if we're ignoring the given streamId
        /// </summary>
        /// <param name="streamId">stream ID for the given call</param>
        /// <returns></returns>
        private bool ignoringStream(uint streamId)
        {
            return ignoredStreams.Contains(streamId);
        }

        /// <summary>
        /// Add a call with the given streamId to our list of ignored streams
        /// </summary>
        /// <param name="e">P25DataReceviedEvent for the given call</param>
        private void ignoreStream(uint streamId)
        {
            if (!ignoringStream(streamId))
            {
                // If we hit our max number of ignored streams, remove the first one
                if (ignoredStreams.Count >= 32)
                    ignoredStreams.RemoveAt(0);
                // Add the new stream ID to the list
                ignoredStreams.Add(streamId);
            }
        }

        /// <summary>
        /// Remove a call with the given peer/src/dst from our ignored calls list
        /// </summary>
        /// <param name="e"></param>
        private void clearIgnored(uint streamId)
        {
            if (ignoringStream(streamId))
            {
                ignoredStreams.Remove(streamId);
            }
        }
    }
}
