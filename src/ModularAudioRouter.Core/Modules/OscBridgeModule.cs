using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Network;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Bidirectional OSC 1.0 UDP Bridge (TouchOSC / Lemur / TouchDesigner / Resolume / SuperCollider).
/// - Receives 4 customizable OSC address patterns over UDP into smooth audio-rate CV outputs (In CV 1..4)
/// - Streams 4 modular CV inputs out over UDP as rate-limited OSC float messages (Out CV 1..4)
/// - Optional global remote control: incoming /param/&lt;nodeId&gt;/&lt;paramKey&gt; messages directly automate any knob in the patch!
/// Strictly zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class OscBridgeModule : ModuleBase
{
    public const int InCv1 = 0;
    public const int InCv2 = 1;
    public const int InCv3 = 2;
    public const int InCv4 = 3;

    public const int OutCv1 = 0;
    public const int OutCv2 = 1;
    public const int OutCv3 = 2;
    public const int OutCv4 = 3;

    public const int ParamSendRateHz = 0;
    public const int ParamSmoothMs = 1;
    public const int ParamTxEnabled = 2;
    public const int ParamRemoteParams = 3;

    public const int ChannelCount = 4;

    private readonly object _netLock = new();
    private UdpClient? _rxClient;
    private UdpClient? _txClient;
    private CancellationTokenSource? _netCts;
    private Task? _rxTask;
    private Task? _txTask;

    private readonly float[] _rxTargets = new float[ChannelCount];
    private readonly float[] _txLatest = new float[ChannelCount];
    private readonly bool[] _txConnected = new bool[ChannelCount];
    private readonly float[] _lastTxSent = [float.NaN, float.NaN, float.NaN, float.NaN];
    private readonly ParameterSmoother[] _smoothers = new ParameterSmoother[ChannelCount];

    private readonly string[] _inAddresses = ["/mar/in/1", "/mar/in/2", "/mar/in/3", "/mar/in/4"];
    private readonly string[] _outAddresses = ["/mar/out/1", "/mar/out/2", "/mar/out/3", "/mar/out/4"];

    private int _listenPort = 8000;
    private int _boundListenPort;
    private string _targetHost = "127.0.0.1";
    private int _targetPort = 9000;
    private volatile bool _isNetworkRunning;

    private long _rxPacketCount;
    private long _txPacketCount;
    private string _lastRxSummary = "Waiting for OSC...";
    private string? _statusError;
    private float _rxPulse;
    private float _txPulse;

    /// <summary>
    /// Optional hook wired by the application to apply incoming <c>/param/&lt;nodeId&gt;/&lt;paramKey&gt;</c>
    /// OSC messages directly to any module parameter in the active patch.
    /// </summary>
    public Action<int, string, float>? OnRemoteParameterMessage;

    public override string TypeId => "osc_bridge";
    public override string DisplayName => "OSC Bridge (UDP)";
    public override ModuleCategory Category => ModuleCategory.Cv;
    public override bool SupportsBypass => true;

    public bool IsNetworkRunning => _isNetworkRunning;
    public int ListenPort
    {
        get => Volatile.Read(ref _listenPort);
        set => Volatile.Write(ref _listenPort, Math.Clamp(value, 0, 65535));
    }

    public int BoundListenPort => Volatile.Read(ref _boundListenPort);

    public string TargetHost
    {
        get => Volatile.Read(ref _targetHost);
        set => Volatile.Write(ref _targetHost, string.IsNullOrWhiteSpace(value) ? "127.0.0.1" : value.Trim());
    }

    public int TargetPort
    {
        get => Volatile.Read(ref _targetPort);
        set => Volatile.Write(ref _targetPort, Math.Clamp(value, 1, 65535));
    }

    public long RxPacketCount => Interlocked.Read(ref _rxPacketCount);
    public long TxPacketCount => Interlocked.Read(ref _txPacketCount);
    public string LastRxSummary => Volatile.Read(ref _lastRxSummary);
    public string? StatusError => Volatile.Read(ref _statusError);
    public float RxPulse => Volatile.Read(ref _rxPulse);
    public float TxPulse => Volatile.Read(ref _txPulse);

    public string GetInAddress(int ch) => (uint)ch < ChannelCount ? Volatile.Read(ref _inAddresses[ch]) : string.Empty;
    public void SetInAddress(int ch, string addr)
    {
        if ((uint)ch >= ChannelCount || string.IsNullOrWhiteSpace(addr)) return;
        string clean = addr.Trim();
        if (!clean.StartsWith('/')) clean = "/" + clean;
        Volatile.Write(ref _inAddresses[ch], clean);
    }

    public string GetOutAddress(int ch) => (uint)ch < ChannelCount ? Volatile.Read(ref _outAddresses[ch]) : string.Empty;
    public void SetOutAddress(int ch, string addr)
    {
        if ((uint)ch >= ChannelCount || string.IsNullOrWhiteSpace(addr)) return;
        string clean = addr.Trim();
        if (!clean.StartsWith('/')) clean = "/" + clean;
        Volatile.Write(ref _outAddresses[ch], clean);
    }

    public float GetLiveRxValue(int ch) => (uint)ch < ChannelCount ? Volatile.Read(ref _rxTargets[ch]) : 0f;
    public float GetLiveTxValue(int ch) => (uint)ch < ChannelCount ? Volatile.Read(ref _txLatest[ch]) : 0f;

    public OscBridgeModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InCv1, "Out CV 1", PortKind.Cv, PortDirection.Input, "CV channel 1 streamed out as OSC float message"),
                new PortDescriptor(InCv2, "Out CV 2", PortKind.Cv, PortDirection.Input, "CV channel 2 streamed out as OSC float message"),
                new PortDescriptor(InCv3, "Out CV 3", PortKind.Cv, PortDirection.Input, "CV channel 3 streamed out as OSC float message"),
                new PortDescriptor(InCv4, "Out CV 4", PortKind.Cv, PortDirection.Input, "CV channel 4 streamed out as OSC float message"),
            ],
            [
                new PortDescriptor(OutCv1, "In CV 1", PortKind.Cv, PortDirection.Output, "Smoothed CV output driven by OSC In Address 1"),
                new PortDescriptor(OutCv2, "In CV 2", PortKind.Cv, PortDirection.Output, "Smoothed CV output driven by OSC In Address 2"),
                new PortDescriptor(OutCv3, "In CV 3", PortKind.Cv, PortDirection.Output, "Smoothed CV output driven by OSC In Address 3"),
                new PortDescriptor(OutCv4, "In CV 4", PortKind.Cv, PortDirection.Output, "Smoothed CV output driven by OSC In Address 4"),
            ],
            [
                new ParameterDescriptor(ParamSendRateHz, "send_rate_hz", "TX Rate", 5f, 60f, 30f, "Hz"),
                new ParameterDescriptor(ParamSmoothMs, "smooth_ms", "CV Smooth", 0f, 150f, 12f, "ms"),
                new ParameterDescriptor(ParamTxEnabled, "tx_enabled", "Stream CV Out (TX)", 0f, 1f, 1f, "", ParameterScale.Bool),
                new ParameterDescriptor(ParamRemoteParams, "remote_params", "Allow /param/<id>/<key>", 0f, 1f, 1f, "", ParameterScale.Bool),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        float ms = MathF.Max(0.5f, GetParameter(ParamSmoothMs));
        for (int c = 0; c < ChannelCount; c++)
        {
            _smoothers[c].Prepare(sampleRate, ms);
        }
    }

    public override void Reset()
    {
        base.Reset();
        for (int c = 0; c < ChannelCount; c++)
        {
            _smoothers[c].Reset(Volatile.Read(ref _rxTargets[c]));
            _lastTxSent[c] = float.NaN;
        }
    }

    public bool StartNetwork(out string? error)
    {
        StopNetwork();
        error = null;
        Volatile.Write(ref _statusError, null);

        lock (_netLock)
        {
            try
            {
                int port = ListenPort;
                var rx = new UdpClient(new IPEndPoint(IPAddress.Any, port));
                int bound = ((IPEndPoint?)rx.Client.LocalEndPoint)?.Port ?? port;
                var tx = new UdpClient();
                var cts = new CancellationTokenSource();

                _rxClient = rx;
                _txClient = tx;
                _netCts = cts;
                Volatile.Write(ref _boundListenPort, bound);
                _isNetworkRunning = true;

                for (int c = 0; c < ChannelCount; c++) _lastTxSent[c] = float.NaN;

                _rxTask = Task.Run(() => ReceiveLoopAsync(rx, cts.Token), cts.Token);
                _txTask = Task.Run(() => TransmitLoopAsync(tx, cts.Token), cts.Token);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Volatile.Write(ref _statusError, ex.Message);
                StopNetworkLocked();
                return false;
            }
        }
    }

    public void StopNetwork()
    {
        lock (_netLock)
        {
            StopNetworkLocked();
        }
    }

    private void StopNetworkLocked()
    {
        _isNetworkRunning = false;
        Volatile.Write(ref _boundListenPort, 0);

        try { _netCts?.Cancel(); } catch { }
        try { _rxClient?.Close(); } catch { }
        try { _rxClient?.Dispose(); } catch { }
        try { _txClient?.Close(); } catch { }
        try { _txClient?.Dispose(); } catch { }

        _rxClient = null;
        _txClient = null;

        try { _rxTask?.Wait(300); } catch { }
        try { _txTask?.Wait(300); } catch { }
        _rxTask = null;
        _txTask = null;

        try { _netCts?.Dispose(); } catch { }
        _netCts = null;
    }

    /// <summary>
    /// Immediately transmits a single <c>/mar/ping 1.0</c> OSC message to TargetHost:TargetPort.
    /// </summary>
    public bool SendTestPing(out string? error)
    {
        error = null;
        try
        {
            byte[] payload = OscPacketCodec.EncodeFloat("/mar/ping", 1.0f);
            using var sender = new UdpClient();
            sender.Send(payload, payload.Length, TargetHost, TargetPort);
            Interlocked.Increment(ref _txPacketCount);
            Volatile.Write(ref _txPulse, 1f);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Volatile.Write(ref _statusError, ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Processes a decoded OSC message (invoked by the UDP receive loop or directly by tests).
    /// </summary>
    public void HandleIncomingOscMessage(OscMessage msg)
    {
        Volatile.Write(ref _lastRxSummary, $"{msg.Address} = {msg.Value:0.###}");
        Volatile.Write(ref _rxPulse, 1f);

        for (int c = 0; c < ChannelCount; c++)
        {
            string expected = Volatile.Read(ref _inAddresses[c]);
            if (string.Equals(msg.Address, expected, StringComparison.OrdinalIgnoreCase))
            {
                Volatile.Write(ref _rxTargets[c], Math.Clamp(msg.Value, -10f, 10f));
                // TouchOSC 2D XY pad convenience: if message carries 2 floats and hits ch 0/2, populate next channel too
                if (msg.Value2.HasValue && c + 1 < ChannelCount)
                {
                    Volatile.Write(ref _rxTargets[c + 1], Math.Clamp(msg.Value2.Value, -10f, 10f));
                }
            }
        }

        // Optional global remote parameter automation: /param/<nodeId>/<paramKey> <value>
        if (GetParameter(ParamRemoteParams) >= 0.5f &&
            msg.Address.StartsWith("/param/", StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> rest = msg.Address.AsSpan(7);
            int slash = rest.IndexOf('/');
            if (slash > 0 && slash < rest.Length - 1)
            {
                if (int.TryParse(rest[..slash], NumberStyles.Integer, CultureInfo.InvariantCulture, out int nodeId))
                {
                    string paramKey = rest[(slash + 1)..].ToString();
                    OnRemoteParameterMessage?.Invoke(nodeId, paramKey, msg.Value);
                }
            }
        }
    }

    private async Task ReceiveLoopAsync(UdpClient rx, CancellationToken ct)
    {
        var messages = new List<OscMessage>(16);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult packet = await rx.ReceiveAsync(ct).ConfigureAwait(false);
                if (packet.Buffer.Length == 0) continue;

                Interlocked.Increment(ref _rxPacketCount);
                messages.Clear();
                OscPacketCodec.DecodePacket(packet.Buffer, messages);
                for (int i = 0; i < messages.Count; i++)
                {
                    HandleIncomingOscMessage(messages[i]);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                await Task.Delay(15, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _statusError, ex.Message);
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task TransmitLoopAsync(UdpClient tx, CancellationToken ct)
    {
        byte[] packetBuf = new byte[256];
        while (!ct.IsCancellationRequested)
        {
            float rateHz = Math.Clamp(GetParameter(ParamSendRateHz), 5f, 60f);
            int delayMs = Math.Clamp((int)MathF.Round(1000f / rateHz), 15, 250);

            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                if (GetParameter(ParamTxEnabled) < 0.5f) continue;

                string host = TargetHost;
                int port = TargetPort;

                for (int c = 0; c < ChannelCount; c++)
                {
                    if (!Volatile.Read(ref _txConnected[c])) continue;
                    float val = Volatile.Read(ref _txLatest[c]);
                    if (!float.IsNaN(_lastTxSent[c]) && MathF.Abs(val - _lastTxSent[c]) < 1e-4f) continue;

                    string addr = Volatile.Read(ref _outAddresses[c]);
                    int len = OscPacketCodec.EncodeFloat(addr, val, packetBuf);
                    if (len > 0)
                    {
                        await tx.SendAsync(packetBuf.AsMemory(0, len), host, port, ct).ConfigureAwait(false);
                        _lastTxSent[c] = val;
                        Interlocked.Increment(ref _txPacketCount);
                        Volatile.Write(ref _txPulse, 1f);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _statusError, ex.Message);
            }
        }
    }

    public override void Process(in ProcessContext ctx)
    {
        float smoothMs = Math.Clamp(GetParameter(ParamSmoothMs), 0f, 150f);
        bool smooth = smoothMs > 0.2f;

        float rxP = Volatile.Read(ref _rxPulse);
        float txP = Volatile.Read(ref _txPulse);
        float decay = MathF.Exp(-(float)ctx.BlockSize / (ctx.SampleRate * 0.16f));
        if (rxP > 0.001f) Volatile.Write(ref _rxPulse, rxP * decay < 0.005f ? 0f : rxP * decay);
        if (txP > 0.001f) Volatile.Write(ref _txPulse, txP * decay < 0.005f ? 0f : txP * decay);

        for (int c = 0; c < ChannelCount; c++)
        {
            // Sample CV inputs for TX
            bool conn = ctx.IsInputConnected(c);
            Volatile.Write(ref _txConnected[c], conn);
            if (conn)
            {
                float[] inVals = ctx.GetCvIn(c).Values;
                Volatile.Write(ref _txLatest[c], inVals[ctx.BlockSize - 1]);
            }

            // Write smoothed OSC RX values to CV outputs
            float target = Volatile.Read(ref _rxTargets[c]);
            float[] outVals = ctx.GetCvOut(c).Values;
            if (smooth)
            {
                _smoothers[c].Prepare(ctx.SampleRate, smoothMs);
                for (int i = 0; i < ctx.BlockSize; i++)
                {
                    outVals[i] = _smoothers[c].Next(target);
                }
            }
            else
            {
                for (int i = 0; i < ctx.BlockSize; i++)
                {
                    outVals[i] = target;
                }
                _smoothers[c].Reset(target);
            }
        }

        UpdateCvMeter(ctx.GetCvOut(OutCv1));
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteNumber("listenPort", ListenPort);
        writer.WriteString("targetHost", TargetHost);
        writer.WriteNumber("targetPort", TargetPort);

        writer.WriteStartArray("inAddresses");
        for (int c = 0; c < ChannelCount; c++) writer.WriteStringValue(GetInAddress(c));
        writer.WriteEndArray();

        writer.WriteStartArray("outAddresses");
        for (int c = 0; c < ChannelCount; c++) writer.WriteStringValue(GetOutAddress(c));
        writer.WriteEndArray();
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return;

        if (element.TryGetProperty("listenPort", out JsonElement lp) && lp.TryGetInt32(out int p)) ListenPort = p;
        if (element.TryGetProperty("targetHost", out JsonElement th) && th.ValueKind == JsonValueKind.String) TargetHost = th.GetString() ?? "127.0.0.1";
        if (element.TryGetProperty("targetPort", out JsonElement tp) && tp.TryGetInt32(out int t)) TargetPort = t;

        if (element.TryGetProperty("inAddresses", out JsonElement ia) && ia.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement el in ia.EnumerateArray())
            {
                if (idx >= ChannelCount) break;
                if (el.ValueKind == JsonValueKind.String && el.GetString() is string s) SetInAddress(idx, s);
                idx++;
            }
        }

        if (element.TryGetProperty("outAddresses", out JsonElement oa) && oa.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement el in oa.EnumerateArray())
            {
                if (idx >= ChannelCount) break;
                if (el.ValueKind == JsonValueKind.String && el.GetString() is string s) SetOutAddress(idx, s);
                idx++;
            }
        }
    }

    public override void Dispose()
    {
        StopNetwork();
        base.Dispose();
    }
}
