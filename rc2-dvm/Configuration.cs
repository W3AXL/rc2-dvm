using System;
using System.Net;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using fnecore;
using fnecore.P25;
using System.CommandLine;

namespace rc2_dvm
{
    /// <summary>
    /// Valid modes for audio vocoding
    /// </summary>
    public enum VocoderMode
    {
        DMR = 1,
        P25 = 2,
    }
    
    /// <summary>
    /// Class which contains configuration for logging
    /// </summary>
    public class LogConfigObject
    {
        /// <summary>
        /// Logging Display Level
        /// </summary>
        public int DisplayLevel = 1;
        /// <summary>
        /// Logging File Level
        /// </summary>
        public int FileLevel = 1;
        /// <summary>
        /// Path for log files
        /// </summary>
        public string FilePath = ".";
        /// <summary>
        /// Path for activity log files
        /// </summary>
        public string ActivityFilePath = ".";
        /// <summary>
        /// Root name for the log files
        /// </summary>
        public string FileRoot = "dvm-rc2";
    }

    /// <summary>
    /// Class representing a vocoder audio configuration
    /// </summary>
    public class AudioConfigObject
    {
        public uint AudioHighCut = 3500;

        public float RxAudioGain = 1.0f;

        public float RxVocoderGain = 3.0f;

        public bool RxVocoderAGC = false;

        public float TxAudioGain = 1.0f;

        public float TxVocoderGain = 3.0f;

        /// <summary>
        /// Whether to play TX audio through the local default speakers
        /// </summary>
        public bool TxLocalRepeat = false;

        /// <summary>
        /// Whether to enable tone detection logic for the channel
        /// </summary>
        public bool TxToneDetection = false;
        /// <summary>
        /// Ratio of tone frequency to rest of FFT
        /// </summary>
        public int TxToneRatio = 90;
        /// <summary>
        /// Number of sequential tone detections required before a tone is transmitted
        /// </summary>
        public int TxToneHits = 3;
        /// <summary>
        /// Lower limit for tone detection in Hz
        /// </summary>
        public int TxToneLowerLimit = 280;
        /// <summary>
        /// Upper limit for tone detection in Hz
        /// </summary>
        public int TxToneUpperLimit = 3000;
        /// <summary>
        /// Size of the RX audio jitter buffer in ms
        /// </summary>
        public int RxJitterBufferMs = 60;
        /// <summary>
        /// Amount of silence before the ATG tone, to handle the console's unmute delay
        /// </summary>
        public int AtgToneSilenceMs = 0;
    }

    /// <summary>
    /// Types of encryption algos
    /// </summary>
    public enum Algorithm : byte
    {
        CLEAR   = P25Defines.P25_ALGO_UNENCRYPT,
        DES     = P25Defines.P25_ALGO_DES,
        AES     = P25Defines.P25_ALGO_AES,
        ARC4    = P25Defines.P25_ALGO_ARC4,
    }

    /// <summary>
    /// Class representing a system talkgroup
    /// </summary>
    public class TalkgroupConfigObject
    {
        /// <summary>
        /// Destination TGID
        /// </summary>
        public uint DestinationId;
        /// <summary>
        /// Destination Timeslot
        /// </summary>
        public byte Timeslot = 1;
        /// <summary>
        /// Talkgroup Name
        /// </summary>
        public string Name;
        /// <summary>
        /// Talkgroup encryption algorithm
        /// </summary>
        public byte AlgId = P25Defines.P25_ALGO_UNENCRYPT;
        /// <summary>
        /// Encryption key ID
        /// </summary>
        public ushort KeyId = 0;
        /// <summary>
        /// Encryption strapped or toglable
        /// </summary>
        public bool Strapped = false;
        /// <summary>
        /// Whether or not this talkgroup is included in the scanlist
        /// </summary>
        public bool Scan = true;
        /// <summary>
        /// Whether the talkgroup is nuisance deleted (should not be configured in the yml, internal use only)
        /// </summary>
        public bool NuisanceDeleted = false;
    }

    /// <summary>
    /// Configuration for each virtual channel that connects to dvm-rc2
    /// </summary>
    public class VirtualChannelConfigObject
    {
        /// <summary>
        /// Name of this virtual channel
        /// </summary>
        public string Name = "VirtualChannel";
        /// <summary>
        /// Zone text for RC2
        /// </summary>
        public string Zone = "";
        /// <summary>
        /// Listen address for the console client to connect to
        /// </summary>
        public IPAddress ListenAddress = IPAddress.Parse("0.0.0.0");
        /// <summary>
        /// Listen port for the console client to connect to
        /// </summary>
        public int ListenPort = 8810;
        /// <summary>
        /// Whether this virtual channel is DMR or P25
        /// </summary>
        public VocoderMode Mode = VocoderMode.DMR;
        /// <summary>
        /// Audio configuration for this virtual channel's vocoder (overrides global audio config)
        /// </summary>
        public AudioConfigObject? Audio;
        /// <summary>
        /// Source ID (aka Radio ID) for this virtual channel
        /// </summary>
        public uint SourceId;
        /// <summary>
        /// List of available talkgroups for this virtual channel (overrides master talkgroup list)
        /// </summary>
        public List<TalkgroupConfigObject>? Talkgroups;
        /// <summary>
        /// The talkgroup that this channel starts on, and reverts to on a press of the HOME softkey
        /// </summary>
        public string? HomeTalkgroup;
        /// <summary>
        /// Whether this channel is RX-only or not (TX disabled)
        /// </summary>
        public bool RxOnly = false;
        /// <summary>
        /// Whether to send grant demands on call start
        /// </summary>
        public bool TxGrantDemands = false;
        /// <summary>
        /// Whether to only pass RX traffic for the configured key and not any key
        /// </summary>
        public bool StrictKeyMapping = true;
        /// <summary>
        /// Announcement talkgroup for the virtual channel
        /// </summary>
        public uint AnnouncementGroup = 0;
        /// <summary>
        /// Whether to play a tone when an ATG call is received
        /// </summary>
        public bool AnnouncementGroupTone = false;
        /// <summary>
        /// Override of global scan config for this virtual channel only
        /// </summary>
        public ScanConfigObject? Scan;
        /// <summary>
        /// Whether to print periodic audio latency reports
        /// </summary>
        public bool AudioLatencyReports = false;
        /// <summary>
        /// Whether to print periodic rount trip time reports
        /// </summary>
        public bool RttReports = false;
    }

    /// <summary>
    /// Network Configuration
    /// </summary>
    public class NetworkConfigObject
    {
        /// <summary>
        /// Peer ID of this RC2-DVM instance
        /// </summary>
        public uint PeerId;
        /// <summary>
        /// Address of the FNE to connect to
        /// </summary>
        public string Address;
        /// <summary>
        /// Port of the FNE to connect to
        /// </summary>
        public int Port = 62031;
        /// <summary>
        /// FNE access password
        /// </summary>
        public string Password;
        /// <summary>
        /// Whether the FNE connection is encrypted
        /// </summary>
        public bool Encrypted = false;
        /// <summary>
        /// Preshared key for FNE encryption
        /// </summary>
        public string PresharedKey;
        /// <summary>
        /// Preshared key for KMF data exchanges
        /// </summary>
        public string KmfPresharedKey;
        /// <summary>
        /// Source ID to use for KMF key requests, defaults to the channel requesting the key otherwise
        /// </summary>
        public uint? KeyRequestSrcId;
        /// <summary>
        /// Time between FNE pings
        /// </summary>
        public int PingTime = 5;
        /// <summary>
        /// Network identity for the peer
        /// </summary>
        public string Identity = "RC2DVM";
        /// <summary>
        /// Whether to send talkgroup affiliations to the master
        /// </summary>
        public bool SendChannelAffiliations = false;
        /// <summary>
        /// Whether to allow diagnostic transfers to the FNE
        /// </summary>
        public bool AllowDiagnosticTransfer = true;
        /// <summary>
        /// Whether to enable additional debug messages
        /// </summary>
        public bool Debug = false;
        /// <summary>
        /// List of allowed subnets/networks for incoming console connections
        /// </summary>
        public List<IPNetwork> AllowedNetworks = new();
    }

    public class EncryptionConfigObject
    {
        /// <summary>
        /// Full path to the plaintext encryption file
        /// </summary>
        public string KeyFile = "";
        /// <summary>
        /// Path to a file containing the EKC container password (first source tried). Keep it readable only by the account running rc2-dvm
        /// </summary>
        public string KeyFilePasswordFile = "";
        /// <summary>
        /// Name of an environment variable holding the EKC container password (set it empty to disable this source)
        /// </summary>
        public string KeyFilePasswordEnv = "RC2DVM_EKC_PASSWORD";
        /// <summary>
        /// Whether to prompt for the EKC container password on the terminal when no other source provides it and a terminal is attached
        /// </summary>
        public bool KeyFilePrompt = true;
    }

    public class ScanConfigObject
    {
        /// <summary>
        /// Whether talkback is enabled
        /// </summary>
        public bool Talkback = false;
        /// <summary>
        /// Hangtime to stay on a channel before reverting
        /// </summary>
        public int Hangtime = 3000;
    }

    public class ConfigObject
    {
        /// <summary>
        /// Logging Config
        /// </summary>
        public LogConfigObject Log = new LogConfigObject();
        /// <summary>
        /// Network Config
        /// </summary>
        public NetworkConfigObject Network = new NetworkConfigObject();
        /// <summary>
        /// Encryption Config
        /// </summary>
        public EncryptionConfigObject Encryption = new EncryptionConfigObject();
        /// <summary>
        /// Global Audio Config
        /// </summary>
        public AudioConfigObject Audio = new AudioConfigObject();
        /// <summary>
        /// Global Scan Config
        /// </summary>
        public ScanConfigObject Scan = new ScanConfigObject();
        /// <summary>
        /// Global List of Talkgroups
        /// </summary>
        public List<TalkgroupConfigObject>? Talkgroups;
        /// <summary>
        /// Configured Virtual Channels
        /// </summary>
        public List<VirtualChannelConfigObject> VirtualChannels = new List<VirtualChannelConfigObject>();
    }
}
