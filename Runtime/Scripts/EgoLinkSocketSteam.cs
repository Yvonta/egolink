using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using NativeWebSocket;
using UnityEngine;
using UnityEngine.UI;

public enum MouthVowel
{
    None = 0,
    A = 1,
    E = 2,
    O = 3
}

public struct EgoLinkSocketStreamPackage
{
    public const int HeaderSize = 16;
    public const int MaxPayloadSize = 4096;
    public const int FixedWireSize = HeaderSize + MaxPayloadSize; // 4112 bytes

    public uint Fixed;
    public ushort Version;
    public ushort Type;
    public uint Serial;
    public uint PayloadLen;
    public byte[] Payload;

    public byte[] ToBytes(bool padToFixedStructSize = true)
    {
        int len = Payload != null ? Mathf.Min(Payload.Length, MaxPayloadSize) : 0;
        int totalSize = padToFixedStructSize ? FixedWireSize : (HeaderSize + len);
        byte[] buffer = new byte[totalSize];

        BitConverter.GetBytes(Fixed).CopyTo(buffer, 0);
        BitConverter.GetBytes(Version).CopyTo(buffer, 4);
        BitConverter.GetBytes(Type).CopyTo(buffer, 6);
        BitConverter.GetBytes(Serial).CopyTo(buffer, 8);
        BitConverter.GetBytes((uint)len).CopyTo(buffer, 12);

        if (len > 0)
        {
            Buffer.BlockCopy(Payload, 0, buffer, HeaderSize, len);
        }

        return buffer;
    }

    public static bool TryFromBytes(byte[] data, out EgoLinkSocketStreamPackage pkg)
    {
        pkg = default;
        if (data == null || data.Length < HeaderSize)
        {
            return false;
        }

        uint fixedVal = BitConverter.ToUInt32(data, 0);
        ushort version = BitConverter.ToUInt16(data, 4);
        ushort type = BitConverter.ToUInt16(data, 6);
        uint serial = BitConverter.ToUInt32(data, 8);
        uint payloadLen = BitConverter.ToUInt32(data, 12);

        if (payloadLen > MaxPayloadSize || data.Length < HeaderSize + payloadLen)
        {
            return false;
        }

        byte[] payload = new byte[payloadLen];
        if (payloadLen > 0)
        {
            Buffer.BlockCopy(data, HeaderSize, payload, 0, (int)payloadLen);
        }

        pkg = new EgoLinkSocketStreamPackage
        {
            Fixed = fixedVal,
            Version = version,
            Type = type,
            Serial = serial,
            PayloadLen = payloadLen,
            Payload = payload
        };
        return true;
    }
}

[RequireComponent(typeof(AudioSource))]
public class EgoLinkSocketSteam : MonoBehaviour
{
    public enum MicActivityState
    {
        Idle,
        Speaking,
        Hangover,
        MutedByPlayback
    }

    private const ushort PackageTypeText = 1;
    private const ushort PackageTypePcm16kShort = 2;
    private const ushort PackageTypeEndOfStream = 3;

    private const int SourceSampleRate = 16000;
    private const int MicClipLengthSeconds = 2;
    private const int MaxSamplesPerPacket = EgoLinkSocketStreamPackage.MaxPayloadSize / sizeof(short); // 2048
    private const int RingBufferCapacitySamples = SourceSampleRate * 30;
    private const int MaxQueuedFrames = 64;

    [Header("WebSocket")]
    [SerializeField] private string serverUrl = "wss://yvonta.net:8079/";
    [SerializeField] private string subprotocol = "persona-protocol";
    [SerializeField] private uint magicFixed = 0xDEADBEEF;
    [SerializeField] private ushort protocolVersion = 1;
    [SerializeField] private bool padToFixedBusPackageSize = true;
    [SerializeField] private bool logTxWireBytes = false;
    [SerializeField, Range(10, 200)] private int prebufferMs = 40;
    [SerializeField] private bool logStreamStats = true;

    [Header("RX Gain & Lip-Sync")]
    [SerializeField] private bool enableAutoGain = true;
    [SerializeField, Range(1.0f, 3.0f)] private float maxGain = 3.0f;

    [Header("Connection & Reconnect")]
    [SerializeField] private float reconnectDelaySeconds = 2f;
    [SerializeField] private bool autoReconnect = true;

    [Header("Mic VAD & Streaming")]
    [SerializeField] private string microphoneDevice = "";
    [SerializeField, Range(0.0005f, 0.5f)] private float speechThreshold = 0.015f;
    [SerializeField] private float silenceHangoverSeconds = 0.8f;
    [SerializeField, Range(160, MaxSamplesPerPacket)] private int txChunkSamples = 1024;
    [SerializeField, Range(64, EgoLinkSocketStreamPackage.MaxPayloadSize)] private int maxServerPayloadBytes =
        EgoLinkSocketStreamPackage.MaxPayloadSize;

    [Header("Mic Activity Monitor")]
    [SerializeField] private bool logMicStateChanges = true;
    [SerializeField] private Text micStatusText;
    [SerializeField] private Image micActivityIndicator;

    public event Action<string> OnChatMessageReceived;

    public MicActivityState CurrentMicState { get; private set; } = MicActivityState.Idle;
    public float CurrentMicPeak => lastMicPeak;
    public float HangoverRemainingSeconds =>
        isMicStreaming ? Mathf.Max(0f, silenceHangoverSeconds - (Time.unscaledTime - lastVoiceTime)) : 0f;
    public MouthVowel CurrentMouthVowel { get; private set; } = MouthVowel.None;
    public float CurrentRxRms { get; private set; }
    public string LastReceivedChat { get; private set; } = string.Empty;

    private WebSocket websocket;
    private int connectionId;
    private readonly Queue<byte[]> outboundQueue = new Queue<byte[]>();
    private bool isSending;
    private uint nextSerial = 1;
    private float nextReconnectTime;
    private bool isConnecting;
    private bool isQuitting;

    private AudioSource audioSource;
    private readonly float[] ringBuffer = new float[RingBufferCapacitySamples];
    private readonly object bufferLock = new object();
    private int writePos;
    private int readPos;
    private int availableSamples;
    private bool isPrebuffering = true;
    private float resamplePhase;
    private int outputSampleRate = 48000;

    private string micDeviceName;
    private AudioClip micClip;
    private float[] micReadBuffer;
    private int micReadPos;
    private bool isMicStreaming;
    private float lastVoiceTime = -999f;
    private float lastMicPeak;
    private readonly byte[] txPayloadBuffer = new byte[EgoLinkSocketStreamPackage.MaxPayloadSize];

    private int rxAudioPackets;
    private int rxAudioBytes;
    private int txAudioPackets;
    private int txEndPackets;
    private float nextStatsLogTime;

    private void Awake()
    {
        outputSampleRate = AudioSettings.outputSampleRate > 0 ? AudioSettings.outputSampleRate : SourceSampleRate;

        audioSource = GetComponent<AudioSource>();
        audioSource.playOnAwake = false;
        audioSource.loop = true;

        var silentClip = AudioClip.Create("PcmStreamKeepAlive", SourceSampleRate, 1, SourceSampleRate, false);
        audioSource.clip = silentClip;
        audioSource.Play();
    }

    private void Start()
    {
        Application.runInBackground = true;

        if (Microphone.devices != null && Microphone.devices.Length > 0)
        {
            Debug.Log("Available mics: " + string.Join(", ", Microphone.devices));
        }

        StartMicrophone();
        UpdateMicActivityState(Time.unscaledTime);
        StartConnect();
    }

    private void StartConnect()
    {
        if (isQuitting || isConnecting)
        {
            return;
        }

        isConnecting = true;
        isSending = false;
        outboundQueue.Clear();
        int activeId = ++connectionId;

        _ = ConnectInternalAsync(activeId);
    }

    private async Task ConnectInternalAsync(int activeId)
    {
        if (websocket != null)
        {
            WebSocket previous = websocket;
            websocket = null;
            if (previous.State == WebSocketState.Open || previous.State == WebSocketState.Connecting)
            {
                try
                {
                    await previous.Close();
                }
                catch
                {
                    // Ignore errors when closing previous socket
                }
            }
        }

        if (isQuitting || activeId != connectionId)
        {
            isConnecting = false;
            return;
        }

        WebSocket ws = !string.IsNullOrEmpty(subprotocol)
            ? new WebSocket(serverUrl, new List<string> { subprotocol })
            : new WebSocket(serverUrl);

        websocket = ws;

        ws.OnOpen += () =>
        {
            if (activeId != connectionId || websocket != ws || isQuitting) return;
            isConnecting = false;
            Debug.Log("Connected to BUSPACKAGE WebSocket.");
            FlushOutboundQueue();
        };

        ws.OnError += (err) =>
        {
            if (activeId != connectionId || websocket != ws) return;
            isConnecting = false;
            isSending = false;
            Debug.LogError($"WebSocket error: {err}");
        };

        ws.OnClose += (code) =>
        {
            if (activeId != connectionId || websocket != ws) return;
            isConnecting = false;
            isSending = false;
            isMicStreaming = false;
            outboundQueue.Clear();
            nextReconnectTime = Time.unscaledTime + reconnectDelaySeconds;
            Debug.Log($"WebSocket closed: {code}");
        };

        ws.OnMessage += (bytes) =>
        {
            if (activeId != connectionId || websocket != ws || isQuitting) return;
            if (!EgoLinkSocketStreamPackage.TryFromBytes(bytes, out EgoLinkSocketStreamPackage pkg))
            {
                Debug.LogWarning($"Invalid BUSPACKAGE frame ({bytes.Length} bytes).");
                return;
            }

            if (pkg.Fixed != magicFixed)
            {
                Debug.LogWarning($"Unexpected magic header: 0x{pkg.Fixed:X8}");
                return;
            }

            HandlePackage(pkg);
        };

        try
        {
            await ws.Connect();
            if (activeId != connectionId || websocket != ws || isQuitting)
            {
                return;
            }

            if (ws.State != WebSocketState.Open)
            {
                isConnecting = false;
                nextReconnectTime = Time.unscaledTime + reconnectDelaySeconds;
            }
        }
        catch (Exception ex)
        {
            if (activeId != connectionId) return;
            isConnecting = false;
            isSending = false;
            nextReconnectTime = Time.unscaledTime + reconnectDelaySeconds;
            Debug.LogWarning($"WebSocket connect failed: {ex.Message}");
        }
    }

    private string ResolveMicrophoneDeviceName()
    {
        if (string.IsNullOrEmpty(microphoneDevice) || Microphone.devices == null || Microphone.devices.Length == 0)
        {
            return null;
        }

        for (int i = 0; i < Microphone.devices.Length; i++)
        {
            if (Microphone.devices[i] == microphoneDevice)
            {
                return Microphone.devices[i];
            }
        }

        for (int i = 0; i < Microphone.devices.Length; i++)
        {
            if (Microphone.devices[i].IndexOf(microphoneDevice, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return Microphone.devices[i];
            }
        }

        Debug.LogWarning($"Configured microphone '{microphoneDevice}' not found. Falling back to OS default.");
        return null;
    }

    public void StartMicrophone()
    {
        StopMicrophone();

        if (Microphone.devices == null || Microphone.devices.Length == 0)
        {
            Debug.LogWarning("No microphone device found.");
            return;
        }

        micDeviceName = ResolveMicrophoneDeviceName();
        micClip = Microphone.Start(micDeviceName, loop: true, lengthSec: MicClipLengthSeconds, frequency: SourceSampleRate);
        micReadBuffer = new float[SourceSampleRate * MicClipLengthSeconds];
        micReadPos = 0;
        isMicStreaming = false;
        lastVoiceTime = -999f;
        lastMicPeak = 0f;

        string label = micDeviceName ?? "System Default";
        if (micClip == null)
        {
            Debug.LogError($"Failed to start microphone ({label}).");
        }
        else
        {
            Debug.Log($"Microphone started ({label}) at {SourceSampleRate} Hz.");
        }
    }

    public void StopMicrophone()
    {
        if (isMicStreaming)
        {
            SendEndOfStreamPackage();
        }

        if (micClip != null && Microphone.IsRecording(micDeviceName))
        {
            Microphone.End(micDeviceName);
        }

        micClip = null;
        micReadPos = 0;
        isMicStreaming = false;
    }

    public void SendChatText(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        byte[] utf8 = Encoding.UTF8.GetBytes(message);
        SendPayload(PackageTypeText, utf8);
    }

    private void SendEndOfStreamPackage()
    {
        if (SendPayload(PackageTypeEndOfStream, Array.Empty<byte>()))
        {
            isMicStreaming = false;
            txEndPackets++;
        }
    }

    private void CheckEndOfStreamOnSilence(float now)
    {
        if (!isMicStreaming)
        {
            return;
        }

        if (websocket == null || websocket.State != WebSocketState.Open)
        {
            isMicStreaming = false;
            return;
        }

        if (IsIncomingAudioPlaying() || (now - lastVoiceTime) >= silenceHangoverSeconds)
        {
            SendEndOfStreamPackage();
        }
    }

    private void Update()
    {
        float now = Time.unscaledTime;

        if (websocket != null)
        {
#if !UNITY_WEBGL || UNITY_EDITOR
            websocket.DispatchMessageQueue();
#endif
        }

        ProcessMicrophoneStream(now);
        CheckEndOfStreamOnSilence(now);
        UpdateMicActivityState(now);
        FlushOutboundQueue();

        if (!isQuitting)
        {
            bool isClosed = websocket == null || websocket.State == WebSocketState.Closed;
            if (autoReconnect && !isConnecting && isClosed && now >= nextReconnectTime)
            {
                nextReconnectTime = now + reconnectDelaySeconds;
                Debug.Log($"Reconnecting to {serverUrl}...");
                StartConnect();
            }
        }

        if (logStreamStats && now >= nextStatsLogTime)
        {
            nextStatsLogTime = now + 1f;
            int avail;
            bool prebuf;
            lock (bufferLock)
            {
                avail = availableSamples;
                prebuf = isPrebuffering;
            }

            if (avail == 0)
            {
                CurrentMouthVowel = MouthVowel.None;
                CurrentRxRms = 0f;
            }

            int micPos = (micClip != null && Microphone.IsRecording(micDeviceName))
                ? Microphone.GetPosition(micDeviceName)
                : -1;

            Debug.Log($"PCM stats | outRate={outputSampleRate} | rxPkts={rxAudioPackets} | rxBytes={rxAudioBytes} | txPkts={txAudioPackets} | txEnd={txEndPackets} | q={outboundQueue.Count} | state={CurrentMicState} | micPos={micPos} | peak={lastMicPeak:F4} | micStreaming={isMicStreaming} | bufSamples={avail} | prebuf={prebuf} | vowel={CurrentMouthVowel}");
        }
    }

    private void FlushOutboundQueue()
    {
        if (isQuitting || isSending || websocket == null || websocket.State != WebSocketState.Open)
        {
            return;
        }

        if (outboundQueue.Count == 0)
        {
            return;
        }

        byte[] frame = outboundQueue.Dequeue();
        isSending = true;
        _ = SendFrameAsync(websocket, frame);
    }

    private async Task SendFrameAsync(WebSocket ws, byte[] frame)
    {
        try
        {
            if (ws != null && ws.State == WebSocketState.Open && !isQuitting)
            {
                await ws.Send(frame);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"WebSocket send failed: {ex.Message}");
        }
        finally
        {
            isSending = false;
        }
    }

    private bool IsIncomingAudioPlaying()
    {
        lock (bufferLock)
        {
            return availableSamples > 0 || !isPrebuffering;
        }
    }

    private int GetEffectiveMaxSamplesPerPacket()
    {
        int maxBytes = Mathf.Clamp(maxServerPayloadBytes, sizeof(short), EgoLinkSocketStreamPackage.MaxPayloadSize);
        return Mathf.Clamp(Mathf.Min(txChunkSamples, maxBytes / sizeof(short)), 1, MaxSamplesPerPacket);
    }

    private void ProcessMicrophoneStream(float now)
    {
        if (micClip == null || websocket == null || websocket.State != WebSocketState.Open)
        {
            return;
        }

        if (!Microphone.IsRecording(micDeviceName))
        {
            return;
        }

        int currentMicPos = Microphone.GetPosition(micDeviceName);
        if (currentMicPos <= 0)
        {
            return;
        }

        int clipSamples = micClip.samples;
        int unreadSamples = (currentMicPos - micReadPos + clipSamples) % clipSamples;
        if (unreadSamples <= 0)
        {
            return;
        }

        if (IsIncomingAudioPlaying())
        {
            if (isMicStreaming)
            {
                SendEndOfStreamPackage();
            }
            micReadPos = currentMicPos;
            return;
        }

        int maxStepSamples = GetEffectiveMaxSamplesPerPacket();

        int maxLagSamples = maxStepSamples * 4;
        if (unreadSamples > maxLagSamples)
        {
            int skipSamples = unreadSamples - maxLagSamples;
            micReadPos = (micReadPos + skipSamples) % clipSamples;
            unreadSamples = maxLagSamples;
        }

        micClip.GetData(micReadBuffer, 0);

        int stepCount = Mathf.Min(maxStepSamples, unreadSamples);
        float peak = 0f;

        for (int i = 0; i < stepCount; i++)
        {
            float s = Mathf.Abs(micReadBuffer[(micReadPos + i) % clipSamples]);
            if (s > peak)
            {
                peak = s;
            }
        }

        lastMicPeak = peak;

        if (peak >= speechThreshold)
        {
            lastVoiceTime = now;
            isMicStreaming = true;
        }

        if (isMicStreaming && outboundQueue.Count < 8)
        {
            SendPcm16ChunkFromFloatBuffer(micReadBuffer, micReadPos, stepCount, clipSamples);
        }

        micReadPos = (micReadPos + stepCount) % clipSamples;
    }

    private void UpdateMicActivityState(float now)
    {
        MicActivityState nextState;

        if (IsIncomingAudioPlaying())
        {
            nextState = MicActivityState.MutedByPlayback;
        }
        else if (!isMicStreaming)
        {
            nextState = MicActivityState.Idle;
        }
        else if ((now - lastVoiceTime) <= 0.15f)
        {
            nextState = MicActivityState.Speaking;
        }
        else
        {
            nextState = MicActivityState.Hangover;
        }

        if (nextState != CurrentMicState)
        {
            CurrentMicState = nextState;
            if (logMicStateChanges)
            {
                Debug.Log($"Mic state -> {CurrentMicState} | peak={lastMicPeak:F4} | hangoverLeft={HangoverRemainingSeconds:F2}s");
            }
        }

        if (micStatusText != null)
        {
            micStatusText.text = $"Mic: {CurrentMicState} | peak={lastMicPeak:F3} | tx={txAudioPackets} | end={txEndPackets}";
        }

        if (micActivityIndicator != null)
        {
            micActivityIndicator.color = CurrentMicState switch
            {
                MicActivityState.Speaking => Color.green,
                MicActivityState.Hangover => new Color(1f, 0.8f, 0.1f),
                MicActivityState.MutedByPlayback => Color.cyan,
                _ => Color.gray
            };
        }
    }

    private void SendPcm16ChunkFromFloatBuffer(float[] source, int startIdx, int sampleCount, int clipSamples)
    {
        int clampedSamples = Mathf.Min(sampleCount, GetEffectiveMaxSamplesPerPacket());
        int byteCount = clampedSamples * sizeof(short);

        for (int i = 0; i < clampedSamples; i++)
        {
            float sample = Mathf.Clamp(source[(startIdx + i) % clipSamples], -1f, 1f);
            short pcm16 = (short)(sample < 0f ? sample * 32768f : sample * 32767f);
            int outIdx = i * 2;
            txPayloadBuffer[outIdx] = (byte)(pcm16 & 0xFF);
            txPayloadBuffer[outIdx + 1] = (byte)((pcm16 >> 8) & 0xFF);
        }

        byte[] exactPayload = new byte[byteCount];
        Buffer.BlockCopy(txPayloadBuffer, 0, exactPayload, 0, byteCount);
        if (SendPayload(PackageTypePcm16kShort, exactPayload))
        {
            txAudioPackets++;
        }
    }

    public bool SendPayload(ushort type, byte[] payloadBytes)
    {
        if (websocket == null || websocket.State != WebSocketState.Open || isQuitting) return false;

        int maxAllowed = Mathf.Clamp(maxServerPayloadBytes, 0, EgoLinkSocketStreamPackage.MaxPayloadSize);
        if (type == PackageTypeText && maxAllowed >= EgoLinkSocketStreamPackage.MaxPayloadSize)
        {
            maxAllowed = EgoLinkSocketStreamPackage.MaxPayloadSize - 1;
        }

        int safeLen = payloadBytes != null ? Mathf.Min(payloadBytes.Length, maxAllowed) : 0;
        byte[] safePayload = safeLen > 0 ? new byte[safeLen] : Array.Empty<byte>();
        if (safeLen > 0)
        {
            Buffer.BlockCopy(payloadBytes, 0, safePayload, 0, safeLen);
        }

        var pkg = new EgoLinkSocketStreamPackage
        {
            Fixed = magicFixed,
            Version = protocolVersion,
            Type = type,
            Serial = nextSerial++,
            PayloadLen = (uint)safeLen,
            Payload = safePayload
        };

        bool enforceFixed = padToFixedBusPackageSize;
        byte[] wireBytes = pkg.ToBytes(enforceFixed);
        int expectedSize = enforceFixed
            ? EgoLinkSocketStreamPackage.FixedWireSize
            : (EgoLinkSocketStreamPackage.HeaderSize + safeLen);

        if (wireBytes.Length != expectedSize)
        {
            Debug.LogError($"Unexpected wire size {wireBytes.Length} (expected {expectedSize}).");
            return false;
        }

        if (outboundQueue.Count < MaxQueuedFrames)
        {
            outboundQueue.Enqueue(wireBytes);
        }
        else
        {
            outboundQueue.Dequeue();
            outboundQueue.Enqueue(wireBytes);
        }

        if (logTxWireBytes)
        {
            uint wireMagic = wireBytes.Length >= 4 ? BitConverter.ToUInt32(wireBytes, 0) : 0;
            Debug.Log($"TX type={type} serial={pkg.Serial} magic=0x{wireMagic:X8} payloadLen={safeLen} wireBytes={wireBytes.Length} q={outboundQueue.Count}");
        }

        FlushOutboundQueue();
        return true;
    }

    private void HandlePackage(EgoLinkSocketStreamPackage pkg)
    {
        if (pkg.Type == PackageTypePcm16kShort)
        {
            EnqueuePcm16Short(pkg.Payload, (int)pkg.PayloadLen);
            return;
        }

        string text = Encoding.UTF8.GetString(pkg.Payload, 0, (int)pkg.PayloadLen);
        if (pkg.Type == PackageTypeText)
        {
            LastReceivedChat = text;
            Debug.Log($"CHAT serial={pkg.Serial}: {text}");
            OnChatMessageReceived?.Invoke(text);
            return;
        }

        Debug.Log($"RX type={pkg.Type} ver={pkg.Version} serial={pkg.Serial} len={pkg.PayloadLen} data={text}");
    }

    private static MouthVowel EstimateVowel(float rms, float peak)
    {
        if (rms < 0.02f) return MouthVowel.None;
        if (peak > 0.55f && rms > 0.14f) return MouthVowel.A;
        if (rms > 0.08f) return MouthVowel.E;
        return MouthVowel.O;
    }

    private void EnqueuePcm16Short(byte[] payload, int byteCount)
    {
        if (payload == null || byteCount < 2) return;

        rxAudioPackets++;
        rxAudioBytes += byteCount;

        int sampleCount = byteCount / sizeof(short);
        float peak = 0f;
        double sumSq = 0.0;

        float[] normalizedSamples = new float[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            int idx = i * 2;
            short sample = (short)(payload[idx] | (payload[idx + 1] << 8));
            float norm = Mathf.Clamp(sample / 32768f, -1f, 1f);
            normalizedSamples[i] = norm;

            float absVal = Mathf.Abs(norm);
            if (absVal > peak) peak = absVal;
            sumSq += norm * norm;
        }

        float gain = 1f;
        if (enableAutoGain && peak > 0.001f)
        {
            gain = Mathf.Clamp(1f / peak, 1f, maxGain);
        }

        float rms = (float)Math.Sqrt(sumSq / sampleCount) * gain;
        CurrentRxRms = rms;
        CurrentMouthVowel = EstimateVowel(rms, Mathf.Clamp01(peak * gain));

        lock (bufferLock)
        {
            for (int i = 0; i < sampleCount; i++)
            {
                float finalSample = Mathf.Clamp(normalizedSamples[i] * gain, -1f, 1f);
                ringBuffer[writePos] = finalSample;
                writePos = (writePos + 1) % RingBufferCapacitySamples;

                if (availableSamples < RingBufferCapacitySamples)
                {
                    availableSamples++;
                }
                else
                {
                    readPos = (readPos + 1) % RingBufferCapacitySamples;
                }
            }
        }
    }

    private void OnAudioFilterRead(float[] data, int channels)
    {
        if (channels <= 0) return;

        float step = (float)SourceSampleRate / outputSampleRate;
        int frameCount = data.Length / channels;
        int targetPrebufferSamples = Mathf.Clamp(
            Mathf.RoundToInt((prebufferMs / 1000f) * SourceSampleRate),
            1,
            RingBufferCapacitySamples - 1
        );

        lock (bufferLock)
        {
            if (isPrebuffering)
            {
                if (availableSamples < targetPrebufferSamples)
                {
                    Array.Clear(data, 0, data.Length);
                    return;
                }
                isPrebuffering = false;
            }

            for (int i = 0; i < frameCount; i++)
            {
                float sampleValue = 0f;

                if (availableSamples > 0)
                {
                    sampleValue = ringBuffer[readPos];
                    resamplePhase += step;

                    while (resamplePhase >= 1f && availableSamples > 0)
                    {
                        resamplePhase -= 1f;
                        readPos = (readPos + 1) % RingBufferCapacitySamples;
                        availableSamples--;
                    }
                }
                else
                {
                    isPrebuffering = true;
                    resamplePhase = 0f;
                }

                int baseIndex = i * channels;
                for (int ch = 0; ch < channels; ch++)
                {
                    data[baseIndex + ch] = sampleValue;
                }
            }
        }
    }

    private void OnApplicationQuit()
    {
        Cleanup();
    }

    private void OnDestroy()
    {
        Cleanup();
    }

    private void Cleanup()
    {
        if (isQuitting) return;
        isQuitting = true;
        connectionId++;
        StopMicrophone();
        outboundQueue.Clear();

        if (websocket != null)
        {
            WebSocket ws = websocket;
            websocket = null;
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.Connecting)
            {
                _ = ws.Close();
            }
        }
    }
}
