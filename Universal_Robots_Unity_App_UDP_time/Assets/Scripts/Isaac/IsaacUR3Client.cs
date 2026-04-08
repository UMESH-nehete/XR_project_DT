using UnityEngine;
using System;
using System.Text;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using TMPro;

// =============================================================================
// NTP SYNCHRONIZATION CLASS
// =============================================================================
public class NTPSync
{
    private const long NTP_DELTA = 2208988800L; // Seconds between 1900 and 1970

    private string _ntpServer;
    private int _syncInterval;
    private int _numSamples;

    private readonly object _offsetLock = new object();
    private long _offsetMs = 0;
    private bool _syncOk = false;
    private bool _running = false;
    private Thread _syncThread;

    public NTPSync(string ntpServer = "pool.ntp.org", int syncInterval = 60, int numSamples = 5)
    {
        _ntpServer = ntpServer;
        _syncInterval = syncInterval;
        _numSamples = numSamples;
    }

    private long? QueryNTP(float timeout = 2.0f)
    {
        try
        {
            // Create NTP request packet (48 bytes, LI=0, VN=3, Mode=3)
            byte[] packet = new byte[48];
            packet[0] = 0x1B; // LI=0, VN=3, Mode=3

            using (UdpClient client = new UdpClient())
            {
                client.Client.ReceiveTimeout = (int)(timeout * 1000);
                client.Client.SendTimeout = (int)(timeout * 1000);

                IPEndPoint endpoint = new IPEndPoint(Dns.GetHostAddresses(_ntpServer)[0], 123);

                // Record local time before sending
                long t1LocalMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                client.Send(packet, packet.Length, endpoint);

                IPEndPoint remoteEP = new IPEndPoint(IPAddress.Any, 0);
                byte[] response = client.Receive(ref remoteEP);

                // Record local time after receiving
                long t4LocalMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                if (response.Length < 48)
                    return null;

                // Extract transmit timestamp (bytes 40-47)
                uint seconds = (uint)((response[40] << 24) | (response[41] << 16) |
                                      (response[42] << 8) | response[43]);
                uint fraction = (uint)((response[44] << 24) | (response[45] << 16) |
                                       (response[46] << 8) | response[47]);

                // Convert NTP time to Unix milliseconds
                long ntpTimeMs = (seconds - NTP_DELTA) * 1000L + (fraction * 1000L / uint.MaxValue);

                // Calculate offset: offset = ntp_time - ((t1 + t4) / 2)
                long localMidMs = (t1LocalMs + t4LocalMs) / 2;
                long offsetMs = ntpTimeMs - localMidMs;

                return offsetMs;
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[NTPSync] Query failed: {e.Message}");
            return null;
        }
    }

    private bool SyncOnce()
    {
        List<long> offsets = new List<long>();

        for (int i = 0; i < _numSamples; i++)
        {
            long? offset = QueryNTP();
            if (offset.HasValue)
            {
                offsets.Add(offset.Value);
            }
            Thread.Sleep(100); // Small delay between queries
        }

        if (offsets.Count >= 1)
        {
            // Use median for robustness
            offsets.Sort();
            long medianOffset = offsets[offsets.Count / 2];

            lock (_offsetLock)
            {
                if (_syncOk)
                {
                    // Blend with previous offset to avoid jumps
                    _offsetMs = (long)(0.7 * _offsetMs + 0.3 * medianOffset);
                }
                else
                {
                    _offsetMs = medianOffset;
                }
                _syncOk = true;
            }

            Debug.Log($"[NTPSync] Synced with {_ntpServer}: offset = {_offsetMs} ms");
            return true;
        }
        else
        {
            Debug.LogWarning($"[NTPSync] WARNING: Failed to sync with {_ntpServer}");
            return false;
        }
    }

    private void SyncLoop()
    {
        while (_running)
        {
            SyncOnce();

            // Sleep in small increments to allow quick shutdown
            for (int i = 0; i < _syncInterval && _running; i++)
            {
                Thread.Sleep(1000);
            }
        }
    }

    public void Start()
    {
        Debug.Log($"[NTPSync] Starting NTP sync with {_ntpServer}...");

        // Initial sync (blocking)
        bool success = SyncOnce();
        if (!success)
        {
            Debug.LogWarning("[NTPSync] WARNING: Initial NTP sync failed. Continuing with uncorrected time.");
        }

        // Start background thread for periodic sync
        _running = true;
        _syncThread = new Thread(SyncLoop);
        _syncThread.IsBackground = true;
        _syncThread.Start();
    }

    public void Stop()
    {
        _running = false;
        if (_syncThread != null && _syncThread.IsAlive)
        {
            _syncThread.Join(2000);
        }
        Debug.Log("[NTPSync] Stopped.");
    }

    public long GetCorrectedTimeMs()
    {
        long localMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_offsetLock)
        {
            return localMs + _offsetMs;
        }
    }

    public long GetOffsetMs()
    {
        lock (_offsetLock)
        {
            return _offsetMs;
        }
    }

    public bool IsSynced()
    {
        lock (_offsetLock)
        {
            return _syncOk;
        }
    }
}

// =============================================================================
// MAIN CLIENT CLASS
// =============================================================================

public class IsaacUR3Client : MonoBehaviour
{
    // --- SHARED DATA ---
    // Your link scripts read this array.
    public static float[] JointAnglesRad = new float[6];
    
    // Timing timestamps — kept for backward compatibility, but LatencyLogger
    // reads from LatestState instead of these directly.
    public static long T0_InputCapture     = 0;
    public static long T1_PacketSent       = 0;
    public static long T6_UnityReceived    = 0;
    public static long T3_IsaacReceived    = 0;
    public static long T4_PhysicsApplied   = 0;
    public static long T5_IsaacSend        = 0;
    public static long T1_ForLastResponse  = 0;
    public static int  LastReceivedSeqPublic  = -1;
    public static int  LastReceivedCmdSeq     = -1;

    // ── Published state snapshot (thread-safe) ───────────────────────────────
    // LatencyLogger reads this instead of individual statics so all fields
    // always come from the SAME packet — no torn reads, no mismatched pairs.
    public static readonly object StateLock = new object();
    public static IsaacState LatestState = null;

    [Header("UI Assignments")]
    public TMP_InputField ipInput;        
    public TMP_Text statusText;           
    public GameObject connectionPanel;    

    [Header("UDP Settings")]
    public string defaultIP = "192.168.1.228"; 
    public int sendPort = 11020;    
    public int listenPort = 11021;  

    [Header("Calibration")]
    public float[] visualOffsets = new float[6]; 
    public float[] jointSigns = new float[] { 1, 1, 1, 1, 1, 1 };

    // --- INTERNAL UDP VARS ---
    [Serializable] 
    public class IsaacState 
    { 
        public int   seq;
        public int   cmd_seq_echo;  // echoed Unity cmd_seq — pairing key
        public long  t0_echo;       // echoed Unity T0 UTC ms — input capture time
        public long  t1_echo;       // echoed Unity T1 UTC ms — used for RTT
        public long  t3_recv;       // T3: Isaac recvfrom() — monotonic ns
        public long  t4_physics;    // T4: Isaac physics applied — monotonic ns
        public long  t5_send;       // T5: Isaac sendto() — monotonic ns
        public long  t6_unity;      // T6: Unity recvfrom() — UTC ms (filled here, not by Isaac)
        public float[] state; 
    }

    private UdpClient  _udpSender;
    private UdpClient  _udpReceiver;
    private IPEndPoint _serverEndPoint;
    private Thread     _receiveThread;
    private bool       _isRunning          = false;
    private int        _lastReceivedSeq    = -1;
    private int        _cmdSeq             = 0;
    private int        _lastConsumedCmdSeq = -1;

    // Queue for passing received JSON + T6 from background thread to main thread
    private Queue<string> _receivedQueue = new Queue<string>();
    private object        _queueLock     = new object();
    private long          _pendingT6     = 0;

    private StreamWriter _packetWriter;
    private string       _packetLogPath;

    // NTP Synchronization
    private NTPSync _ntpSync;

    void Start()
    {
        if (ipInput != null) ipInput.text = defaultIP;
        UpdateStatus("Ready (UDP+Time)...", Color.white);

        // Initialize NTP synchronization
        _ntpSync = new NTPSync("pool.ntp.org", 60, 5);
        _ntpSync.Start();

        // Initialize packet log file
        string packetTimestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        _packetLogPath = Path.Combine(Application.persistentDataPath, $"packet_log_{packetTimestamp}.csv");
        Debug.Log($"[IsaacUR3Client] Packet logging to: {_packetLogPath}");

        try
        {
            _packetWriter = new StreamWriter(
                new FileStream(_packetLogPath, FileMode.Create, FileAccess.Write, FileShare.Read));
            _packetWriter.AutoFlush = true;

            // Write header
            _packetWriter.WriteLine("seq,cmd_seq_echo,t0_echo,t1_echo,t3_recv,t4_physics,t5_send,t6_unity,joint1,joint2,joint3,joint4,joint5,joint6");
        }
        catch (Exception e)
        {
            Debug.LogError($"[IsaacUR3Client] Could not open packet log file: {e.Message}");
        }
    }

    public void Connect()
    {
        string ip = (ipInput != null) ? ipInput.text : defaultIP;
        if (string.IsNullOrEmpty(ip)) ip = defaultIP;
        UpdateStatus("Connecting...", Color.yellow);

        try
        {
            _udpSender = new UdpClient();
            _serverEndPoint = new IPEndPoint(IPAddress.Parse(ip), sendPort);
            
            if (_udpReceiver != null) _udpReceiver.Close();
            _udpReceiver = new UdpClient(listenPort);
            _udpReceiver.Client.ReceiveBufferSize = 1024 * 1024; 

            // Send a quick packet from the receive socket so the server learns this port.
            // This ensures the server can reply to the same port we're listening on.
            try
            {
                byte[] probe = Encoding.UTF8.GetBytes("{\"handshake_rx\":1}");
                _udpReceiver.Send(probe, probe.Length, _serverEndPoint);
            }
            catch (Exception) { }

            _lastReceivedSeq    = -1;
            _lastConsumedCmdSeq = -1;
            _isRunning          = true;

            _receiveThread = new Thread(ReceiveLoop);
            _receiveThread.IsBackground = true;
            _receiveThread.Start();

            Debug.Log($" UDP Connected! Listening on {listenPort}");
            UpdateStatus("Connected!", Color.green);
            
            StartCoroutine(SendHandshakeLoop());
            Invoke("HidePanel", 1.0f); 
        }
        catch (Exception e)
        {
            Debug.LogError($"UDP Init Error: {e.Message}");
            UpdateStatus("Connection Failed", Color.red);
        }
    }

    // --- RECEIVE LOOP — background thread ---
    // Only stamps T6 and enqueues the raw JSON. All statics and LatestState
    // are written in Update() on the main thread — no cross-thread data races.
    private void ReceiveLoop()
    {
        IPEndPoint remoteEndPoint = new IPEndPoint(IPAddress.Any, 0);
        while (_isRunning)
        {
            try
            {
                byte[] data = _udpReceiver.Receive(ref remoteEndPoint);
                long t6 = _ntpSync.GetCorrectedTimeMs(); // T6: NTP-corrected milliseconds

                if (data == null || data.Length == 0) continue;
                string json = Encoding.UTF8.GetString(data);

                lock (_queueLock)
                {
                    _receivedQueue.Enqueue(json);
                    _pendingT6 = t6;
                }
            }
            catch (SocketException)   { if (!_isRunning) break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception) { }
        }
    }

    // --- UPDATE — main thread ---
    // Drains the receive queue and processes packets safely here.
    void Update()
    {
        List<string> toProcess = null;
        long snappedT6 = 0;
        lock (_queueLock)
        {
            if (_receivedQueue.Count > 0)
            {
                toProcess  = new List<string>(_receivedQueue);
                _receivedQueue.Clear();
                snappedT6  = _pendingT6;
            }
        }

        if (toProcess == null) return;

        foreach (var json in toProcess)
        {
            try
            {
                IsaacState packet = JsonUtility.FromJson<IsaacState>(json);
                if (packet == null || packet.state == null || packet.state.Length != 6) continue;

                packet.t6_unity = snappedT6;

                // Log every received packet (before any processing checks)
                if (_packetWriter != null)
                {
                    try
                    {
                        _packetWriter.WriteLine(
                            $"{packet.seq}," +
                            $"{packet.cmd_seq_echo}," +
                            $"{packet.t0_echo}," +
                            $"{packet.t1_echo}," +
                            $"{packet.t3_recv}," +
                            $"{packet.t4_physics}," +
                            $"{packet.t5_send}," +
                            $"{packet.t6_unity}," +
                            $"{packet.state[0]}," +
                            $"{packet.state[1]}," +
                            $"{packet.state[2]}," +
                            $"{packet.state[3]}," +
                            $"{packet.state[4]}," +
                            $"{packet.state[5]}");
                    }
                    catch (Exception e)
                    {
                        Debug.LogWarning($"[IsaacUR3Client] Packet log write error: {e.Message}");
                    }
                }

                if (packet.seq > _lastReceivedSeq)
                {
                    _lastReceivedSeq = packet.seq;

                    // cmd_seq guard: only accept echoes that are newer than the last consumed one.
                    // This ensures T1_ForLastResponse is always paired with the correct send.
                    if (packet.cmd_seq_echo > _lastConsumedCmdSeq && packet.t1_echo > 0)
                    {
                        _lastConsumedCmdSeq  = packet.cmd_seq_echo;
                        T1_ForLastResponse   = packet.t1_echo;
                        T0_InputCapture      = packet.t0_echo;
                    }
                    else
                    {
                        T1_ForLastResponse   = T1_PacketSent; // fallback for first few frames
                    }

                    T6_UnityReceived      = snappedT6;
                    T3_IsaacReceived      = packet.t3_recv;
                    T4_PhysicsApplied     = packet.t4_physics;
                    T5_IsaacSend          = packet.t5_send;
                    LastReceivedSeqPublic = packet.seq;
                    LastReceivedCmdSeq    = packet.cmd_seq_echo;

                    // Publish the fully-populated packet as a single atomic swap.
                    // LatencyLogger reads under StateLock — all fields always from same packet.
                    lock (StateLock)
                    {
                        LatestState = packet;
                    }

                    for (int i = 0; i < 6; i++)
                    {
                        JointAnglesRad[i] = (packet.state[i] * jointSigns[i]) + (visualOffsets[i] * Mathf.Deg2Rad);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"IsaacUR3Client: failed to process packet: {ex.Message}");
            }
        }
    }

    // --- SENDING ---
    // T0 = input-capture time (UTC ms), passed from VRRobotInput on the rising edge.
    // T1 = send time stamped here just before sock.Send().
    public void SendDelta(int index, float amount, long t0 = 0)
    {
        if (_udpSender != null)
        {
            long t1 = _ntpSync.GetCorrectedTimeMs(); // T1: NTP-corrected milliseconds
            T1_PacketSent = t1;

            int seq = Interlocked.Increment(ref _cmdSeq);

            string json = string.Format(CultureInfo.InvariantCulture,
                "{{\"delta\": [{0}, {1}], \"t0\": {2}, \"t1\": {3}, \"cmd_seq\": {4}}}",
                index, amount, t0, t1, seq);
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            try { _udpSender.Send(bytes, bytes.Length, _serverEndPoint); } catch {}
        }
    }
    
    System.Collections.IEnumerator SendHandshakeLoop()
    {
        while (_isRunning)
        {
            if (JointAnglesRad[0] == 0 && _lastReceivedSeq == -1) 
            {
                 string json = "{\"handshake\": 1}";
                 byte[] bytes = Encoding.UTF8.GetBytes(json);
                 try { _udpSender.Send(bytes, bytes.Length, _serverEndPoint); } catch {}
            }
            yield return new WaitForSeconds(1.0f);
        }
    }

    void UpdateStatus(string message, Color color)
    {
        if (statusText != null) { statusText.text = message; statusText.color = color; }
    }

    void HidePanel() { if (connectionPanel != null) connectionPanel.SetActive(false); }

    void OnApplicationQuit()
    {
        _isRunning = false;
        try { if (_udpReceiver != null) _udpReceiver.Close(); } catch {}
        try { if (_udpSender   != null) _udpSender.Close();   } catch {}
        try { if (_receiveThread != null && _receiveThread.IsAlive) _receiveThread.Join(500); } catch {}
        try { _packetWriter?.Close(); } catch { /* ignore */ }
        try { _ntpSync?.Stop(); } catch { /* ignore */ }
    }
}
