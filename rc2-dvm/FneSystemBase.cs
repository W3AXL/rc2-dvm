using Serilog;
using fnecore;
using fnecore.DMR;
using NAudio.Wave;
using fnecore.P25.KMM;

namespace rc2_dvm
{
    /// <summary>
    /// Represents the individual timeslot data status.
    /// </summary>
    public class SlotStatus
    {
        /// <summary>
        /// Rx Start Time
        /// </summary>
        public DateTime RxStart = DateTime.Now;

        /// <summary>
        /// 
        /// </summary>
        public uint RxSeq = 0;

        /// <summary>
        /// Rx RF Source
        /// </summary>
        public uint RxRFS = 0;
        /// <summary>
        /// Tx RF Source
        /// </summary>
        public uint TxRFS = 0;

        /// <summary>
        /// Rx Stream ID
        /// </summary>
        public uint RxStreamId = 0;
        /// <summary>
        /// Tx Stream ID
        /// </summary>
        public uint TxStreamId = 0;

        /// <summary>
        /// Rx TG ID
        /// </summary>
        public uint RxTGId = 0;
        /// <summary>
        /// Tx TG ID
        /// </summary>
        public uint TxTGId = 0;
        /// <summary>
        /// Tx Privacy TG ID
        /// </summary>
        public uint TxPITGId = 0;

        /// <summary>
        /// Rx Time
        /// </summary>
        public DateTime RxTime = DateTime.Now;
        /// <summary>
        /// Tx Time
        /// </summary>
        public DateTime TxTime = DateTime.Now;

        /// <summary>
        /// Rx Type
        /// </summary>
        public FrameType RxType = FrameType.TERMINATOR;

        /** DMR Data */
        /// <summary>
        /// Rx Link Control Header
        /// </summary>
        public LC DMR_RxLC = null;
        /// <summary>
        /// Rx Privacy Indicator Link Control Header
        /// </summary>
        public PrivacyLC DMR_RxPILC = null;
        /// <summary>
        /// Tx Link Control Header
        /// </summary>
        public LC DMR_TxHLC = null;
        /// <summary>
        /// Tx Privacy Link Control Header
        /// </summary>
        public PrivacyLC DMR_TxPILC = null;
        /// <summary>
        /// Tx Terminator Link Control
        /// </summary>
        public LC DMR_TxTLC = null;
    } // public class SlotStatus

    /// <summary>
    /// Struct representing an active talkgroup in the list of active talkgroups
    /// </summary>
    internal struct ActiveTalkgroup
    {
        public uint tgid;
        public byte slot;
        public long lastHeardMs;
    }

    /// <summary>
    /// Implements a FNE system.
    /// </summary>
    public abstract partial class FneSystemBase : fnecore.FneSystemBase
    {
        public abstract Task StartListeningAsync();

        

#if WIN32
        private AmbeVocoder extFullRateVocoder;
        private AmbeVocoder extHalfRateVocoder;
#endif

        private Random rand;

        // List of active calls in the format (tgid, slot, lastReceivedTimestamp)
        private List<ActiveTalkgroup> activeTalkgroups = new List<ActiveTalkgroup>();

        // Lock for the active talkgroups list
        private readonly object activeTalkgroupsLock = new object();

        // Time after which no data is received that an active talkgroup in the list will be cleared
        private const int TALKGROUP_TIMEOUT_MS = 500;

        // Timer called periodically to check on active talkgroups and clear any that haven't received data in the timeout period
        private System.Timers.Timer talkgroupTimer;

        /*
        ** Methods
        */

        /// <summary>
        /// Initializes a new instance of the <see cref="FneSystemBase"/> class.
        /// </summary>
        /// <param name="fne">Instance of <see cref="FneMaster"/> or <see cref="FnePeer"/></param>
        public FneSystemBase(FnePeer fne) : base(fne, RC2DVM.FneLogLevel)
        {
            this.fne = fne;

            this.rand = new Random(Guid.NewGuid().GetHashCode());

            // Call the talkgroup cleanup function every 100ms
            talkgroupTimer = new System.Timers.Timer(100);
            talkgroupTimer.Elapsed += (source, e) => { TalkgroupCleanup(); };
            talkgroupTimer.AutoReset = true;

            // hook logger callback
            this.fne.Logger = (LogLevel level, string message) =>
            {
                switch (level)
                {
                    case LogLevel.WARNING:
                        Log.Logger.Warning("{FneMessage:l}", message);
                        break;
                    case LogLevel.ERROR:
                        Log.Logger.Error("{FneMessage:l}", message);
                        break;
                    case LogLevel.DEBUG:
                        Log.Logger.Debug("{FneMessage:l}", message);
                        break;
                    case LogLevel.FATAL:
                        Log.Logger.Fatal("{FneMessage:l}", message);
                        break;
                    case LogLevel.INFO:
                    default:
                        Log.Logger.Information("{FneMessage:l}", message);
                        break;
                }
            };
        }

        /// <summary>
        /// Starts the main execution loop for this <see cref="FneSystemBase"/>
        /// </summary>
        public override void Start()
        {
            base.Start();
            talkgroupTimer.Start();
        }

        /// <summary>
        /// Stops the main execution loop for this <see cref="FneSystemBase"/>.
        /// </summary>
        public override void Stop()
        {
            talkgroupTimer.Stop();
            base.Stop();
        }

        /// <summary>
        /// Callback used to process whether or not a peer is being ignored for traffic.
        /// </summary>
        /// <param name="peerId">Peer ID</param>
        /// <param name="srcId">Source Address</param>
        /// <param name="dstId">Destination Address</param>
        /// <param name="slot">Slot Number</param>
        /// <param name="callType">Call Type (Group or Private)</param>
        /// <param name="frameType">Frame Type</param>
        /// <param name="dataType">DMR Data Type</param>
        /// <param name="streamId">Stream ID</param>
        /// <returns>True, if peer is ignored, otherwise false.</returns>
        protected override bool PeerIgnored(uint peerId, uint srcId, uint dstId, byte slot, fnecore.CallType callType, FrameType frameType, DMRDataType dataType, uint streamId)
        {
            return false;
        }

        /// <summary>
        /// Event handler used to handle a peer connected event.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        protected override void PeerConnected(object sender, PeerConnectedEvent e)
        {
            return;
        }

        /// <summary>
        /// KMM Key response handler from FNE
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        /// <exception cref="NotImplementedException"></exception>
        protected override void KeyResponse(object sender, KeyResponseEvent e)
        {
            Log.Logger.Information("FNE key response received (message ID 0x{id:X2}, {count} key(s))", e.MessageId, e.KmmKey?.KeysetItem?.Keys?.Count ?? 0);
            byte[] payload = e.Data.Skip(11).ToArray();
            if (e.MessageId == (byte)KmmMessageType.MODIFY_KEY_CMD)
                foreach (VirtualChannel channel in RC2DVM.VirtualChannels)
                {
                    channel.KeyResponseReceived(e);
                }
        }

        /// <summary>
        /// Returns a new stream ID
        /// </summary>
        /// <returns></returns>
        public uint NewStreamId()
        {
            return (uint)rand.Next(int.MinValue, int.MaxValue);
        }

        /// <summary>
        /// Returns true if a tgid/timeslot combination is present in the list of active talkgroups
        /// </summary>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        /// <returns></returns>
        public bool IsTalkgroupActive(uint tgid, byte slot = 1)
        {
            lock(activeTalkgroupsLock)
            {
                int index = activeTalkgroups.FindIndex(tg => tg.tgid == tgid && tg.slot == slot);
                return index != -1;
            }
        }

        /// <summary>
        /// Add a TGID/Slot pair to the list of active talkgroups, or update the last received data timestamp if it's already present
        /// </summary>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        /// <returns>True if a new talkgroup entry was added, false if it already exists</returns>
        public bool AddOrUpdateActiveTalkgroup(uint tgid, byte slot = 1)
        {
            lock (activeTalkgroupsLock)
            {
                // Get current time
                long nowMs = DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond;
                // Check if the entry is already in the list
                int idx = activeTalkgroups.FindIndex(t => t.tgid == tgid && t.slot == slot);
                if (idx != -1)
                {
                    activeTalkgroups[idx] = new() { tgid = tgid, slot = slot, lastHeardMs = nowMs };
                    Log.Logger.Verbose("Updated timestamp for TGID {tg} slot {slot}", tgid, slot);
                    return false;
                }
                else
                {
                    // Add to the list
                    Log.Logger.Debug("Added TGID {tg} slot {slot} to active talkgroup list", tgid, slot);
                    activeTalkgroups.Add(new() { tgid = tgid, slot = slot, lastHeardMs = nowMs });
                    return true;
                }
            }
        }

        /// <summary>
        /// Remove a TGID/Slot pair from the list of active talkgroups
        /// </summary>
        /// <param name="tgid"></param>
        /// <param name="slot"></param>
        /// <returns></returns>
        public bool RemoveActiveTalkgroup(uint tgid, byte slot = 1)
        {
            lock(activeTalkgroupsLock)
            {
                int idx = activeTalkgroups.FindIndex(e => e.tgid == tgid && e.slot == slot);
                if (idx != -1)
                {
                    activeTalkgroups.RemoveAt(idx);
                    Log.Logger.Debug("Removed TGID {tg} slot {slot} from active talkgroup list", tgid, slot);
                    return true;
                }
                else
                {
                    Log.Logger.Error("Tried to remove TGID {tg} slot {slot} not present in active talkgroup list!", tgid, slot);
                    return false;
                }
            }
        }

        /// <summary>
        /// Ran periodically from the talkgroup timeout timer to clear out any active talkgroups that havent received data
        /// </summary>
        private void TalkgroupCleanup()
        {
            // Get current time
            long nowMs = DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond;
            // Iterate over the talkgroup list in reverse so we can remove items without index errors
            for (int i = activeTalkgroups.Count - 1; i >= 0; i--)
            {
                // If the last heard time is greater than our timestamp, remove the entry
                if (nowMs - activeTalkgroups[i].lastHeardMs > TALKGROUP_TIMEOUT_MS)
                {
                    Log.Logger.Warning("TGID {tg} slot {slot}: timing out active talkgroup, no data received", activeTalkgroups[i].tgid, activeTalkgroups[i].slot);
                    activeTalkgroups.RemoveAt(i);
                }
            }
        }

    } // public abstract partial class FneSystemBase : fnecore.FneSystemBase
}
