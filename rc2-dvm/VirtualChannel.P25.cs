using fnecore;
using fnecore.P25;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NWaves;
using NWaves.Filters;
using NWaves.Filters.OnePole;
using NWaves.Signals;
using Serilog;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using System.Threading.Tasks;
using RadioConsole.Protocol;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace rc2_dvm
{
    public partial class VirtualChannel
    {
        private byte[] netLDU1 = new byte[9 * 25];
        private byte[] netLDU2 = new byte[9 * 25];
        private uint p25SeqNo = 0;
        private byte p25N = 0;
        
        // Encryption params
        private byte callAlgoId = P25Defines.P25_ALGO_UNENCRYPT;
        private ushort callKeyId = 0;

        // Frame skip counter for ATG tone
        private int toneAtgFrameSkip = 0;

        // Crypto handler
        P25Crypto crypto = new P25Crypto();

        private byte[] callMi = new byte[P25Defines.P25_MI_LENGTH];

        private static short[] silence = new short[FneSystemBase.MBE_SAMPLES_LENGTH];

        /// <summary>
        /// Lock object for ensuring only one function is handling TX at a time
        /// </summary>
        private readonly object txLock = new();

        /// <summary>
        /// Helper to send a P25 terminator message
        /// </summary>
        /// <param name="srcId"></param>
        /// <param name="dstId"></param>
        /// <param name="grantDemand"></param>
        private void P25TDUHelper(uint srcId, uint dstId, bool grantDemand = false)
        {
            lock (txLock)
            {
                // Send the TDU once if grant demand is enabled
                if (grantDemand)
                {
                    Log.Logger.Debug("({0:l}) Sending P25 TDU grant demand for SrcId {srcId}, DstId {dstId}", Config.Name, srcId, dstId);
                    RC2DVM.fneSystem.SendP25TDU(srcId, dstId, grantDemand);
                }
                else
                {
                    // Pad silence to LDU boundary
                    padLDU(srcId, dstId);

                    // We send 4 TDUs (hacky way to ensure the call end flags don't get missed)
                    for (int i = 0; i < 4; i++)
                    {
                        Log.Logger.Debug("({0:l}) Sending P25 call termination TDU for SrcId {srcId}, DstId {dstId}", Config.Name, srcId, dstId);
                        RC2DVM.fneSystem.SendP25TDU(srcId, dstId, false);
                    }
                }

                p25SeqNo = 0;
                p25N = 0;
            }
        }

        /// <summary>
        /// Helper to encode and transmit PCM audio as P25 IMBE frames.
        /// </summary>
        /// <param name="pcm16"></param>
        /// <param name="forcedSrcId"></param>
        /// <param name="forcedDstId"></param>
        private void P25EncodeAudioFrame(short[] pcm16, uint srcId, uint dstId)
        {
            // Ensure samples are right length
            if (pcm16.Length != FneSystemBase.MBE_SAMPLES_LENGTH)
            {
                throw new ArgumentException($"Input samples not proper length for MBE encoding! Got {pcm16.Length} but need {FneSystemBase.MBE_SAMPLES_LENGTH}");
            }

            // Grab the lock
            lock (txLock)
            {
                // Log.Logger.Debug($"BYTE BUFFER {FneUtils.HexDump(pcm)}");

                // Convert to floats
                float[] fSamples = Utils.PcmToFloat(pcm16);

                // Convert to signal
                DiscreteSignal signal = new DiscreteSignal(waveFormat.SampleRate, fSamples, true);

                // buffer for IMBE codeword
                byte[] imbe = new byte[FneSystemBase.IMBE_BUF_LEN];

                // Detect tone and send tone codeword if detected
                int tone = 0;
                if (Config.Audio.TxToneDetection)
                {
                    tone = toneDetector.Detect(signal);
                }
                if (tone > 0)
                {
                    // Generate the current tone data
                    MBEToneGenerator.IMBEEncodeSingleTone((ushort)tone, imbe);
                    Log.Logger.Debug("({0:l}) P25D: {1} HZ TONE DETECT", Config.Name, tone);
                }

                // Even if we detected a tone above, run the IMBE encoder to ensure no weird glitches

                // Apply filter
                DiscreteSignal filtered = txAudioFilter.ApplyTo(signal);

                // Apply Gain
                filtered = filtered * Config.Audio.TxAudioGain;

                // Convert back to pcm16 samples
                short[] filtered16 = Utils.FloatToPcm(filtered.Samples);

                // TX local repeat
                if (Config.Audio.TxLocalRepeat)
                {
                    byte[] pcm = new byte[filtered16.Length * 2];
                    Buffer.BlockCopy(filtered16, 0, pcm, 0, pcm.Length);
                    bufferedWaveProvider.AddSamples(pcm, 0, pcm.Length);
                }

                //Log.Logger.Debug($"SAMPLE BUFFER {FneUtils.HexDump(filtered16)}");

                // encode PCM samples into IMBE codewords
                byte[] audioImbe = new byte[FneSystemBase.IMBE_BUF_LEN];
#if WIN32
                if (extFullRateVocoder != null)
                    extFullRateVocoder.encode(filtered16, out audioImbe);
                else
                    encoder.encode(filtered16, audioImbe);
#else
                encoder.encode(filtered16, audioImbe);
#endif
                
                // If we didn't detect a tone, write to the main imbe array
                if (tone == 0)
                {
                    //Log.Logger.Debug($"IMBE {FneUtils.HexDump(audioImbe)}");
                    imbe = audioImbe;
                }

#if ENCODER_LOOPBACK_TEST
                short[] samp2 = null;
                int errs = p25Decoder.decode(imbe, out samp2);
                if (samples != null)
                {
                    Log.Logger.Debug($"LOOPBACK_TEST IMBE {FneUtils.HexDump(imbe)}");
                    Log.Logger.Debug($"LOOPBACK_TEST SAMPLE BUFFER {FneUtils.HexDump(samp2)}");

                    int pcmIdx = 0;
                    byte[] pcm2 = new byte[samp2.Length * 2];
                    for (int smpIdx2 = 0; smpIdx2 < samp2.Length; smpIdx2++)
                    {
                        pcm2[pcmIdx + 0] = (byte)(samp2[smpIdx2] & 0xFF);
                        pcm2[pcmIdx + 1] = (byte)((samp2[smpIdx2] >> 8) & 0xFF);
                        pcmIdx += 2;
                    }

                    Log.Logger.Debug($"LOOPBACK_TEST BYTE BUFFER {FneUtils.HexDump(pcm2)}");
                    waveProvider.AddSamples(pcm2, 0, pcm2.Length);
                }
#else
                // Pack the IMBE frame
                P25PackImbeFrame(imbe, srcId, dstId);
#endif
            }
        }

        /// <summary>
        /// Handles optional encrypting of IMBE frames, packing of frames into LDUs, and sending of LDUs once the buffer has filled
        /// </summary>
        /// <param name="imbe"></param>
        /// <param name="srcId"></param>
        /// <param name="dstId"></param>
        /// <returns></returns>
        private bool P25PackImbeFrame(byte[] imbe, uint srcId, uint dstId)
        {
            // Grab lock
            lock (txLock)
            {
                // Check our current P25 indicies and clear any buffers needed
                if (p25N > 17)
                    p25N = 0;
                if (p25N == 0)
                    FneUtils.Memset(netLDU1, 0, 9 * 25);
                if (p25N == 9)
                    FneUtils.Memset(netLDU2, 0, 9 * 25);

                // Encrypt call if encryption selected or strapped
                if (TxTalkgroup.Strapped || Secure)
                {

                    // KEYFAIL if keys aren't loaded
                    if (!loadedKeys.ContainsKey(TxTalkgroup.KeyId))
                    {
                        Log.Logger.Error("({0:l}) KEYFAIL: {TG} ({TGID}) configured for missing Key ID {id}", Config.Name, TxTalkgroup.Name, TxTalkgroup.DestinationId, TxTalkgroup.KeyId);
                        return false;
                    }

                    // Set up initial MI
                    if (p25N == 0)
                    {
                        if (callMi.All(b => b == 0))
                        {
                            Random random = new Random();

                            for (int i = 0; i < P25Defines.P25_MI_LENGTH; i++)
                            {
                                callMi[i] = (byte)random.Next(0x00, 0x100);
                            }
                        }
                        if (!crypto.Prepare(TxTalkgroup.AlgId, TxTalkgroup.KeyId, callMi))
                        {
                            Log.Logger.Error("({0:l}) Failed to prepare crypto params for Key {keyId}", Config.Name, TxTalkgroup.KeyId);
                            return false;
                        }
                        //Log.Logger.Debug("({0:l}) Prepared initial crypto params for TX", Config.Name);
                    }

                    // Encrypt
                    if (!crypto.Process(imbe, p25N < 9U ? P25DUID.LDU1 : P25DUID.LDU2))
                    {
                        Log.Logger.Error("({0:l}) Failed to encrypt call data!", Config.Name);
                        return false;
                    }

                    // Prepare a new MI on last block of LDU2
                    if (p25N == 17U)
                    {
                        P25Crypto.CycleP25Lfsr(callMi);
                        if (!crypto.Prepare(TxTalkgroup.AlgId, TxTalkgroup.KeyId, callMi))
                        {
                            Log.Logger.Error("({0:l}) Failed to prepare crypto params for Key {keyId}", Config.Name, TxTalkgroup.KeyId);
                            return false;
                        }
                    }

                    //Log.Logger.Debug("({0:l}) TG {tg} ({TGID}) is strapped or switched secure", Config.Name, TxTalkgroup.Name, TxTalkgroup.DestinationId);
                }

                // fill the LDU buffers appropriately
                switch (p25N)
                {
                    // LDU1
                    case 0:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 10, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 1:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 26, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 2:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 55, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 3:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 80, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 4:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 105, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 5:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 130, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 6:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 155, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 7:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 180, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 8:
                        Buffer.BlockCopy(imbe, 0, netLDU1, 204, FneSystemBase.IMBE_BUF_LEN);
                        break;

                    // LDU2
                    case 9:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 10, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 10:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 26, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 11:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 55, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 12:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 80, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 13:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 105, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 14:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 130, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 15:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 155, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 16:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 180, FneSystemBase.IMBE_BUF_LEN);
                        break;
                    case 17:
                        Buffer.BlockCopy(imbe, 0, netLDU2, 204, FneSystemBase.IMBE_BUF_LEN);
                        break;
                }

                FnePeer peer = RC2DVM.fneSystem.peer;
                RemoteCallData callData = new RemoteCallData()
                {
                    SrcId = srcId,
                    DstId = dstId,
                    LCO = P25Defines.LC_GROUP
                };

                // Setup crypto params
                CryptoParams cryptoParams = new CryptoParams();
                if (TxTalkgroup.AlgId != P25Defines.P25_ALGO_UNENCRYPT && TxTalkgroup.KeyId > 0 && (TxTalkgroup.Strapped || Secure))
                {
                    cryptoParams.AlgoId = TxTalkgroup.AlgId;
                    cryptoParams.KeyId = TxTalkgroup.KeyId;
                    Array.Copy(callMi, cryptoParams.MI, P25Defines.P25_MI_LENGTH);
                }

                // send P25 LDU1
                if (p25N == 8U)
                {
                    // Update active TG
                    RC2DVM.fneSystem.AddOrUpdateActiveTalkgroup(dstId);

                    ushort pktSeq = 0;
                    if (p25SeqNo == 0U)
                        pktSeq = peer.pktSeq(true);
                    else
                        pktSeq = peer.pktSeq();

                    Log.Logger.Information("({0:l}) P25D: Traffic *VOICE FRAME LDU1* PEER {1} SRC_ID {2} TGID {3} [STREAM ID {4}]", Config.Name, RC2DVM.fneSystem.PeerId, srcId, dstId, txStreamId);

                    byte[] payload = new byte[200];
                    RC2DVM.fneSystem.CreateP25MessageHdr((byte)P25DUID.LDU1, callData, ref payload, cryptoParams);
                    RC2DVM.fneSystem.CreateP25LDU1Message(netLDU1, ref payload, srcId, dstId);

                    peer.SendMasterTraffic(new Tuple<byte, byte>(Constants.NET_FUNC_PROTOCOL, Constants.NET_PROTOCOL_SUBFUNC_P25), payload, pktSeq, txStreamId);
                }

                // send P25 LDU2
                if (p25N == 17U)
                {
                    // Update active TG
                    RC2DVM.fneSystem.AddOrUpdateActiveTalkgroup(dstId);

                    ushort pktSeq = 0;
                    if (p25SeqNo == 0U)
                        pktSeq = peer.pktSeq(true);
                    else
                        pktSeq = peer.pktSeq();

                    Log.Logger.Information("({0:l}) P25D: Traffic *VOICE FRAME LDU2* PEER {1} SRC_ID {2} TGID {3} [STREAM ID {4}]", Config.Name, RC2DVM.fneSystem.PeerId, srcId, dstId, txStreamId);

                    byte[] payload = new byte[200];
                    RC2DVM.fneSystem.CreateP25MessageHdr((byte)P25DUID.LDU2, callData, ref payload, cryptoParams);
                    RC2DVM.fneSystem.CreateP25LDU2Message(netLDU2, ref payload, cryptoParams);

                    peer.SendMasterTraffic(new Tuple<byte, byte>(Constants.NET_FUNC_PROTOCOL, Constants.NET_PROTOCOL_SUBFUNC_P25), payload, pktSeq, txStreamId);
                }

                p25SeqNo++;
                p25N++;
                return true;
            }
        }

        /// <summary>
        /// Pad out the currently in-progress LDU so we don't cut off any end-of-stream audio data
        /// </summary>
        /// <param name="srcId"></param>
        /// <param name="dstId"></param>
        private void padLDU(uint srcId, uint dstId)
        {
            // If we're already at an LDU1/2 boundary, do nothing
            if (p25N % 9 == 0)
                return;

            // Encode silence
            byte[] silenceFrame = new byte[FneSystemBase.IMBE_BUF_LEN];
#if WIN32
            if (extFullRateVocoder != null)
                extFullRateVocoder.encode(silence, out silenceFrame);
            else
                encoder.encode(silence, silenceFrame);
#else
            encoder.encode(silence, silenceFrame);
#endif

            // Pad out silence to LDU boundary
            bool ok = true;
            while (ok && p25N % 9 != 0)
            {
                ok = P25PackImbeFrame((byte[])silenceFrame.Clone(), srcId, dstId);
            }
        }

        /// <summary>
        /// Helper to decode and playback P25 IMBE frames as PCM audio.
        /// </summary>
        /// <param name="ldu"></param>
        /// <param name="e"></param>
        private void P25DecodeAudioFrame(byte[] ldu, P25DataReceivedEvent e, P25DUID duid = P25DUID.LDU1)
        {
            // We've received an LDU so reset the rx data timer
            rxDataTimer.Stop();
            rxDataTimer.Start();

            // If an ATG tone was sent, skip the required number of frames
            if (toneAtgFrameSkip > 0)
            {
                Log.Logger.Debug("ATG tone played, skipping {0} more frames", toneAtgFrameSkip);
                toneAtgFrameSkip--;
                return;
            }

            // Try to deccode audio
            try
            {
                // decode 9 IMBE codewords into PCM samples
                for (int n = 0; n < 9; n++)
                {
                    byte[] imbe = new byte[FneSystemBase.IMBE_BUF_LEN];
                    switch (n)
                    {
                        case 0:
                            Buffer.BlockCopy(ldu, 10, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 1:
                            Buffer.BlockCopy(ldu, 26, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 2:
                            Buffer.BlockCopy(ldu, 55, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 3:
                            Buffer.BlockCopy(ldu, 80, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 4:
                            Buffer.BlockCopy(ldu, 105, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 5:
                            Buffer.BlockCopy(ldu, 130, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 6:
                            Buffer.BlockCopy(ldu, 155, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 7:
                            Buffer.BlockCopy(ldu, 180, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                        case 8:
                            Buffer.BlockCopy(ldu, 204, imbe, 0, FneSystemBase.IMBE_BUF_LEN);
                            break;
                    }

                    //Log.Logger.Debug($"Decoding IMBE buffer: {FneUtils.HexDump(imbe)}");

                    short[] samples = new short[FneSystemBase.MBE_SAMPLES_LENGTH];

                    // Run through crypter
                    crypto.Process(imbe, duid);

                    int errs = 0;
#if WIN32
                    if (extFullRateVocoder != null)
                        errs = extFullRateVocoder.decode(imbe, out samples);
                    else
                        errs = decoder.decode(imbe, samples);
#else
                    errs = decoder.decode(imbe, samples);
#endif
                    if (samples != null)
                    {
                        //Log.Logger.Debug($"({Config.Name}) P25D: Traffic *VOICE FRAME    * PEER {e.PeerId} SRC_ID {e.SrcId} TGID {e.DstId} VC{n} ERRS {errs} [STREAM ID {e.StreamId}]");
                        //Log.Logger.Debug($"IMBE {FneUtils.HexDump(imbe)}");
                        //Log.Logger.Debug($"SAMPLE BUFFER {FneUtils.HexDump(samples)}");

                        if (errs != 0)
                        {
                            Log.Logger.Warning("({0:l}) P25D: Decode Errors: {errs}", Config.Name, errs);
                        }

                        // Convert to floats
                        float[] fSamples = Utils.PcmToFloat(samples);

                        // Apply filter
                        DiscreteSignal signal = new DiscreteSignal(waveFormat.SampleRate, fSamples, true);
                        DiscreteSignal filtered = rxAudioFilter.ApplyTo(signal);

                        // Apply Gain
                        filtered = filtered * Config.Audio.RxAudioGain;

                        // Convert back to pcm16 samples
                        short[] filtered16 = Utils.FloatToPcm(filtered.Samples);

                        // Send to WebRTC
                        //dvmRadio.SendRxPCM16Samples(filtered16, (uint)waveFormat.SampleRate);

                        // Enqueue into RX audio pacer
                        rxPacer.Enqueue(filtered16);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Logger.Error(ex, "({0:l}) Audio Decode Exception", Config.Name);
            }
        }

        /// <summary>
        /// Event handler used to process incoming P25 data.
        /// </summary>
        /// <param name="sender"></param>
        /// <param name="e"></param>
        public void P25DataReceived(P25DataReceivedEvent e, DateTime pktTime)
        {
            // Decode basic call info
            uint sysId = (uint)((e.Data[11U] << 8) | (e.Data[12U] << 0));
            uint netId = FneUtils.Bytes3ToUInt32(e.Data, 16);
            byte control = e.Data[14U];

            // Decode call data into its own array
            byte len = e.Data[23];
            byte[] data = new byte[len];
            for (int i = 24; i < len; i++)
                data[i - 24] = e.Data[i];

            // Check if we're already ignoring this call and return
            if (ignoringStream(e.StreamId))
            {
                return;
            }

            // Check for any of the reasons we should be ignoring call data
            // Ignore if we're not configure for this TG
            if (!HasTalkgroupConfigured(VocoderMode.P25, e.DstId))
            {
                Log.Logger.Debug("({0:l}) Ignoring data from P25 TGID {1}, channel does not have TGID configured", Config.Name, e.DstId);
                ignoreStream(e.StreamId);
            }
            // Ignore if we're not connected
            else if (!Connected)
            {
                Log.Logger.Debug("({0:l}) Ignoring data from P25 TGID {1}, channel is not connected", Config.Name, e.DstId);
                ignoreStream(e.StreamId);
            }
            // Ignore if we're transmitting
            else if (IsTransmitting())
            {
                Log.Logger.Debug("({0:l}) Ignoring data from P25 TGID {1}, channel is currently transmitting", Config.Name, e.DstId);
                ignoreStream(e.StreamId);
            }
            // See if we have the TG selected
            else if (IsTalkgroupSelected(VocoderMode.P25, e.DstId))
            {
                Log.Logger.Debug("({0:l}) P25 RX {1} {2:l}", Config.Name, e.DstId, Enum.GetName(typeof(P25DUID), e.DUID));
            }
            // See if this TG is configured as an announcement TG
            else if (Config.AnnouncementGroup == e.DstId)
            {
                Log.Logger.Debug("({0:l}) P25 ATG {1} {2:l}", Config.Name, e.DstId, Enum.GetName(typeof(P25DUID), e.DUID));
            }
            // Scan RX handler for talkgroups in the scanlist
            else if (Scanning && HasTgInScanlist(Config.Mode, e.DstId) && !IsTgNuisanceDeleted(Config.Mode, e.DstId))
            {
                // Ignore if we're within a hang time and a different tg is currently landed
                if (scanHangTimer.Enabled && (scanLandedTg?.DestinationId != e.DstId))
                {
                    Log.Logger.Debug("({0:l}) Ignoring data from P25 TGID {tgid}, scan hang timer running for another TG ({landedId})", Config.Name, e.DstId, scanLandedTg.DestinationId);
                    ignoreStream(e.StreamId);
                }
                // If the talkgroup is in the scanlist, (re)start the scan hang timer and indicate we've landed on a channel
                else
                {
                    // Get the talkgroup
                    TalkgroupConfigObject? tg = Config.Talkgroups?.FirstOrDefault(t => t.DestinationId == e.DstId);
                    // Null check
                    if (tg == null)
                    {
                        Log.Logger.Warning("({0:l}) Failed to lookup talkgroup for TGID {tgid}", Config.Name, e.DstId);
                        ignoreStream(e.StreamId);
                    }
                    else
                    {
                        // (re)start the scan hang timer
                        scanHangTimer.Stop();
                        scanHangTimer.Start();
                        // Update landed TGID and reset crypto if it's changed
                        if (scanLandedTg != tg)
                        {
                            scanLandedTg = tg;
                            cryptoConfigured = false;
                        }
                        // Setup Crypto if needed and ignore the call if it fails
                        if (!SetupChannelCrypto())
                        {
                            Log.Logger.Warning("({0:l}) Failed to setup crypto for scan landed TG {tg:l} ({tgid}), ignoring call", Config.Name, scanLandedTg.Name, scanLandedTg.DestinationId);
                            ignoreStream(e.StreamId);
                        }
                        else
                        {
                            // Log Print
                            Log.Logger.Debug("({0:l}) P25 SCAN RX {1} ({2:l})", Config.Name, e.DstId, Enum.GetName(e.DUID));
                            // Update the channel name
                            dvmRadio.Status.ChannelName = tg.Name;
                        }
                    }
                }
            }
            // Ignore all other conditions
            else
            {
                Log.Logger.Debug("({0:l}) Ignoring data from P25 TGID {1}, not scanning and not configured for this TG", Config.Name, e.DstId);
                ignoreStream(e.StreamId);
            }

            // if this is an LDU1 and we're not ignoring the call, see if this is the first LDU that contains the MI and other encryption info
            if (e.DUID == P25DUID.LDU1 && !ignoringStream(e.StreamId))
            {
                byte frameType = e.Data[180];
                
                // Get initial MI and enc info from HDU to prevent screech
                if (frameType == P25Defines.P25_FT_HDU_VALID)
                {
                    // Get Alg & KID
                    callAlgoId = e.Data[181];
                    callKeyId = (ushort)(e.Data[182] << 8 | e.Data[183]);
                    // Copy MI
                    Array.Copy(e.Data, 184, callMi, 0, P25Defines.P25_MI_LENGTH);

                    Log.Logger.Debug("({0:l}) P25D HDU: Got KID 0x{kid:X4} Algo {algo:l} for TGID {tgid}", Config.Name, callKeyId, Enum.GetName((Algorithm)callAlgoId), e.DstId);
                    
                    // Only setup crypto for non-clear calls
                    if (callAlgoId != P25Defines.P25_ALGO_UNENCRYPT)
                    {
                        // If we have strict key mapping enabled, the key has to match the talkgroup configuration
                        if (Config.StrictKeyMapping)
                        {
                            // First, check landed scan key
                            if (scanLandedTg != null && callKeyId != scanLandedTg.KeyId)
                            {
                                Log.Logger.Warning("({0:l}) P25D: Ignoring scanning traffic for non-matching key ID 0x{keyID:X4} != 0x{expKeyID:X4} (AlgId 0x{algid:X2})", Config.Name, callKeyId, scanLandedTg.KeyId, callAlgoId);
                                ignoreStream(e.StreamId);
                            }
                            // Next, check selected talgroup key
                            else if (scanLandedTg == null && callKeyId != CurrentTalkgroup.KeyId)
                            {
                                Log.Logger.Warning("({0:l}) P25D: Ignoring traffic for non-matching key ID 0x{keyID:X4} != 0x{expKeyID:X4} (AlgId 0x{algid:X2})", Config.Name, callKeyId, CurrentTalkgroup.KeyId, callAlgoId);
                                ignoreStream(e.StreamId);
                            } 
                        }
                        // Ignore the call if we don't have the key loaded
                        if (!ignoringStream(e.StreamId) && !EnsureKeyLoaded(callKeyId, callAlgoId))
                        {
                            Log.Logger.Warning("({0:l}) P25D: Ignoring traffic for missing key ID 0x{keyID:X4} (AlgId 0x{algid:X2})", Config.Name, callKeyId, callAlgoId);
                            ignoreStream(e.StreamId);
                        }
                        // Assuming all checks passed, set up the crypto engine
                        if (!ignoringStream(e.StreamId))
                        {
                            // Set Key
                            crypto.SetKey(callKeyId, callAlgoId, loadedKeys[callKeyId].GetKey());
                            // Set up crypto engine
                            crypto.Prepare(callAlgoId, callKeyId, callMi);
                            // Log
                            Log.Logger.Debug("({0:l}) Preparing decryption for Key ID {keyID:X4} ({algo:l})", Config.Name, callKeyId, Enum.GetName(typeof(Algorithm), callAlgoId));
                        }
                    }
                }
            }

            // Check to see if this is a new call stream and initialize the call if so
            if (!ignoringStream(e.StreamId) && e.StreamId != status[FneSystemBase.P25_FIXED_SLOT].RxStreamId && ((e.DUID != P25DUID.TDU) && (e.DUID != P25DUID.TDULC)))
            {
                // Debug, dump the LDU
                //Log.Logger.Debug("({0:l}) New call stream, dumping data:", Config.Name);
                //Log.Logger.Debug(FneUtils.HexDump(e.Data));

                callInProgress = true;
                status[FneSystemBase.P25_FIXED_SLOT].RxStart = pktTime;
                
                // Clear MI
                FneUtils.Memset(callMi, 0x00, P25Defines.P25_MI_LENGTH);
                
                // Fix incorrect algo/key IDs
                if (callAlgoId == 0 && callKeyId == 0)
                {
                    Log.Logger.Warning("({0:l}) detected AlgoID 0, resetting to unencrypted!", Config.Name);
                    callAlgoId = P25Defines.P25_ALGO_UNENCRYPT;
                }
                
                // Update state depending on ecryption status
                if (callAlgoId != P25Defines.P25_ALGO_UNENCRYPT)
                    dvmRadio.Status.State = RadioState.Encrypted;
                else
                    dvmRadio.Status.State = RadioState.Receiving;
                
                // Start source ID display callback
                lastSourceId = e.SrcId;
                sourceIdTimer.Start();
                // Start RX data timeout timer
                rxDataTimer.Start();
                // Status update
                dvmRadio.RadioStatusCallback();
                
                // Log
                if (callAlgoId != P25Defines.P25_ALGO_UNENCRYPT)
                {
                    Log.Logger.Information("({0:l}) P25D: *ENC CALL START* PEER {1} SRC_ID {2} TGID {3} ALGO {4:l} KEY 0x{5:X4} [STREAM ID {6}]", Config.Name, e.PeerId, e.SrcId, e.DstId, Enum.GetName(typeof(Algorithm), callAlgoId), callKeyId, e.StreamId);
                }
                else
                {
                    Log.Logger.Information("({0:l}) P25D: *CALL START    * PEER {1} SRC_ID {2} TGID {3} [STREAM ID {4}]", Config.Name, e.PeerId, e.SrcId, e.DstId, e.StreamId);
                }

                // Play a sound if it's an ATG call if so configured
                if (e.DstId == Config.AnnouncementGroup && Config.AnnouncementGroupTone)
                {
                    Log.Logger.Information("({0:l}) P25D: *ATG CALL START* PLAYING TONE", Config.Name);
                    toneAtgFrameSkip = PlayAtgTone();
                }
                
            }

            // Check if the call has ended, and reset our flags if so
            //if ( ((e.DUID == P25DUID.TDU) || (e.DUID == P25DUID.TDULC)) && (status[FneSystemBase.P25_FIXED_SLOT].RxType != FrameType.TERMINATOR))
            if (e.DUID == P25DUID.TDU || e.DUID == P25DUID.TDULC)
            {
                // Log if not ignoring
                if (!ignoringStream(e.StreamId))
                {
                    TimeSpan callDuration = pktTime - status[FneSystemBase.P25_FIXED_SLOT].RxStart;
                    Log.Logger.Information("({0:l}) P25D: Traffic *CALL END       * PEER {1} SRC_ID {2} TGID {3} DUR {4} [STREAM ID {5}]", Config.Name, e.PeerId, e.SrcId, e.DstId, callDuration, e.StreamId);
                    // Reset call
                    resetCall();
                }
                // If we are ignoring the call, and it's over, we can remove it from our ignored calls list
                else
                {
                    clearIgnored(e.StreamId);
                }
                // Return
                return;
            }

            // At this point, if we're supposed to be ignoring the call, we can return
            if (ignoringStream(e.StreamId))
                return;

            // Grab the algo ID from LDU2
            if (e.DUID == P25DUID.LDU2)
                callAlgoId = data[88];

            // At this point, if we're not ignoring the call, not a new call stream, and don't have a call in progress, it's probably late entry
            if (!callInProgress)
            {
                callInProgress = true;
                status[FneSystemBase.P25_FIXED_SLOT].RxStart = pktTime;
                // Update status
                dvmRadio.Status.State = RadioState.Receiving;
                dvmRadio.RadioStatusCallback();
                // Log
                if (callAlgoId != P25Defines.P25_ALGO_UNENCRYPT)
                {
                    Log.Logger.Information("({0:l}) P25D: Traffic *ENC CALL LATE START* PEER {1} SRC_ID {2} TGID {3} ALGO {4:l} KEY 0x{5:X4} [STREAM ID {6}]", Config.Name, e.PeerId, e.SrcId, e.DstId, Enum.GetName(typeof(Algorithm), callAlgoId), callKeyId, e.StreamId);
                }
                else
                {
                    Log.Logger.Information("({0:l}) P25D: Traffic *CALL LATE START    * PEER {1} SRC_ID {2} TGID {3} [STREAM ID {4}]", Config.Name, e.PeerId, e.SrcId, e.DstId, e.StreamId);
                }
            }

            // New MI data
            byte[] newMI = new byte[P25Defines.P25_MI_LENGTH];

            int count = 0;
            switch (e.DUID)
            {
                case P25DUID.LDU1:
                    {
                        // The '62', '63', '64', '65', '66', '67', '68', '69', '6A' records are LDU1
                        if ((data[0U] == 0x62U) && (data[22U] == 0x63U) &&
                            (data[36U] == 0x64U) && (data[53U] == 0x65U) &&
                            (data[70U] == 0x66U) && (data[87U] == 0x67U) &&
                            (data[104U] == 0x68U) && (data[121U] == 0x69U) &&
                            (data[138U] == 0x6AU))
                        {
                            // The '62' record - IMBE Voice 1
                            Buffer.BlockCopy(data, count, netLDU1, 0, 22);
                            count += 22;

                            // The '63' record - IMBE Voice 2
                            Buffer.BlockCopy(data, count, netLDU1, 25, 14);
                            count += 14;

                            // The '64' record - IMBE Voice 3 + Link Control
                            Buffer.BlockCopy(data, count, netLDU1, 50, 17);
                            count += 17;

                            // The '65' record - IMBE Voice 4 + Link Control
                            Buffer.BlockCopy(data, count, netLDU1, 75, 17);
                            count += 17;

                            // The '66' record - IMBE Voice 5 + Link Control
                            Buffer.BlockCopy(data, count, netLDU1, 100, 17);
                            count += 17;

                            // The '67' record - IMBE Voice 6 + Link Control
                            Buffer.BlockCopy(data, count, netLDU1, 125, 17);
                            count += 17;

                            // The '68' record - IMBE Voice 7 + Link Control
                            Buffer.BlockCopy(data, count, netLDU1, 150, 17);
                            count += 17;

                            // The '69' record - IMBE Voice 8 + Link Control
                            Buffer.BlockCopy(data, count, netLDU1, 175, 17);
                            count += 17;

                            // The '6A' record - IMBE Voice 9 + Low Speed Data
                            Buffer.BlockCopy(data, count, netLDU1, 200, 16);
                            count += 16;

                            // decode 9 IMBE codewords into PCM samples
                            P25DecodeAudioFrame(netLDU1, e, P25DUID.LDU1);
                        }
                    }
                    break;
                case P25DUID.LDU2:
                    {
                        // The '6B', '6C', '6D', '6E', '6F', '70', '71', '72', '73' records are LDU2
                        if ((data[0U] == 0x6BU) && (data[22U] == 0x6CU) &&
                            (data[36U] == 0x6DU) && (data[53U] == 0x6EU) &&
                            (data[70U] == 0x6FU) && (data[87U] == 0x70U) &&
                            (data[104U] == 0x71U) && (data[121U] == 0x72U) &&
                            (data[138U] == 0x73U))
                        {
                            // The '6B' record - IMBE Voice 10
                            Buffer.BlockCopy(data, count, netLDU2, 0, 22);
                            count += 22;

                            // The '6C' record - IMBE Voice 11
                            Buffer.BlockCopy(data, count, netLDU2, 25, 14);
                            count += 14;

                            // The '6D' record - IMBE Voice 12 + Encryption Sync
                            Buffer.BlockCopy(data, count, netLDU2, 50, 17);
                            newMI[0] = data[count + 1];
                            newMI[1] = data[count + 2];
                            newMI[2] = data[count + 3];
                            count += 17;

                            // The '6E' record - IMBE Voice 13 + Encryption Sync
                            Buffer.BlockCopy(data, count, netLDU2, 75, 17);
                            newMI[3] = data[count + 1];
                            newMI[4] = data[count + 2];
                            newMI[5] = data[count + 3];
                            count += 17;

                            // The '6F' record - IMBE Voice 14 + Encryption Sync
                            Buffer.BlockCopy(data, count, netLDU2, 100, 17);
                            newMI[6] = data[count + 1];
                            newMI[7] = data[count + 2];
                            newMI[8] = data[count + 3];
                            count += 17;

                            // The '70' record - IMBE Voice 15 + Encryption Sync
                            Buffer.BlockCopy(data, count, netLDU2, 125, 17);
                            callAlgoId = data[count + 1];
                            callKeyId = (ushort)((data[count + 2] << 8) | data[count + 3]);
                            count += 17;

                            // The '71' record - IMBE Voice 16 + Encryption Sync
                            Buffer.BlockCopy(data, count, netLDU2, 150, 17);
                            count += 17;

                            // The '72' record - IMBE Voice 17 + Encryption Sync
                            Buffer.BlockCopy(data, count, netLDU2, 175, 17);
                            count += 17;

                            // The '73' record - IMBE Voice 18 + Low Speed Data
                            Buffer.BlockCopy(data, count, netLDU2, 200, 16);
                            count += 16;

                            // TODO: Actually detect errors and use LFSR instead of just copying the MI
                            Array.Copy(newMI, callMi, P25Defines.P25_MI_LENGTH);

                            // decode 9 IMBE codewords into PCM samples
                            P25DecodeAudioFrame(netLDU2, e, P25DUID.LDU2);
                        }
                    }
                    break;
            }

            // Prepare the crypto processor
            if (callMi != null)
                crypto.Prepare(callAlgoId, callKeyId, callMi);

            // Store current variables
            status[FneSystemBase.P25_FIXED_SLOT].RxRFS = e.SrcId;
            status[FneSystemBase.P25_FIXED_SLOT].RxType = e.FrameType;
            status[FneSystemBase.P25_FIXED_SLOT].RxTGId = e.DstId;
            status[FneSystemBase.P25_FIXED_SLOT].RxTime = pktTime;
            status[FneSystemBase.P25_FIXED_SLOT].RxStreamId = e.StreamId;

            return;
        }
    }
}
