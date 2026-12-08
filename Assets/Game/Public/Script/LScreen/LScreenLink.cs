using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using UnityEngine;

// 只在主线程调用；底层继续使用项目原有 UDPSend / UDPReceive。
[DefaultExecutionOrder(-10000)]
public sealed class LScreenLink : MonoBehaviour
{
    private sealed class Pending
    {
        public List<LScreenPacket> Packets;
        public float LastSent;
    }

    private sealed class Assembly
    {
        public string[] Parts;
        public long Sequence;
        public float Created;
        public int Received;
    }

    public static LScreenLink Instance { get; private set; }
    public event Action<LScreenFrame> Received;
    public event Action PeerRestarted;
    public bool Connected { get { return !string.IsNullOrEmpty(peerId) && UDPSend.Instance != null && UDPSend.Instance.IsConnected; } }
    public double WallTime { get { return Time.realtimeSinceStartup; } }
    public bool ClockReady { get { return true; } }
    public bool IsOwnPacket(LScreenPacket packet) { return packet != null && packet.Sender == bootId; }

    private readonly string bootId = Guid.NewGuid().ToString("N");
    private readonly SortedDictionary<long, Pending> pending = new SortedDictionary<long, Pending>();
    private readonly Dictionary<string, Assembly> assemblies = new Dictionary<string, Assembly>();
    private readonly SortedDictionary<long, LScreenFrame> ordered = new SortedDictionary<long, LScreenFrame>();
    private string peerId;
    private long packetId, nextSequence, expectedSequence = 1;
    private float nextHello, nextCleanup;

    private const int ChunkCharacters = 96;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)] private static void Bootstrap() {
        if (Instance != null) return;
        new GameObject("LScreenLink").AddComponent<LScreenLink>();
    }

    private void Awake() {
        if (Instance != null && Instance != this) { Destroy(gameObject); return; }
        Instance = this;
        DontDestroyOnLoad(gameObject);
    }

    private void Start() {
        Config.ProgramConfig config = Config.ProgramConfig.Instance;
        // 启动时只获取一次常驻流程控制器；墙面由它创建 Resources/二级页面 宿主。
        SceneControl controller = SceneControl.Instance;
        if (controller == null) Debug.LogError("墙面初始化失败，请检查 Resources/二级页面 预制体及其根节点的 SceneControl。");
        if (UDPReceive.Instance == null) gameObject.AddComponent<UDPReceive>();
        if (UDPSend.Instance == null) gameObject.AddComponent<UDPSend>();
    }

    public static string Encode(object value) { return JsonConvert.SerializeObject(value); }
    public static T Decode<T>(string value) { return JsonConvert.DeserializeObject<T>(value); }

    public bool Send(string kind, string flow, int round, object body = null, bool reliable = true, double at = 0d, int stamp = 0) {
        if (!Connected && kind != "Hello") return false;
        LScreenFrame frame = new LScreenFrame { Kind = kind, Flow = flow, Round = round, Json = body == null ? "" : Encode(body), At = at, Stamp = stamp };
        string text = Encode(frame);
        int count = Math.Max(1, (text.Length + ChunkCharacters - 1) / ChunkCharacters);
        if (count > 128) { Debug.LogError("L幕消息过大，请检查题目配置。"); return false; }
        long sequence = reliable ? ++nextSequence : 0;
        long id = ++packetId;
        List<LScreenPacket> packets = new List<LScreenPacket>(count);
        for (int i = 0; i < count; i++)
        {
            int length = Math.Min(ChunkCharacters, text.Length - i * ChunkCharacters);
            packets.Add(new LScreenPacket { Sender = bootId, Target = kind == "Hello" ? "" : peerId, Id = id, Sequence = sequence, Part = i, Count = count, Text = text.Substring(i * ChunkCharacters, length) });
        }
        if (reliable)
        {
            if (pending.Count >= 256) { Debug.LogError("L幕可靠消息积压，暂停本次发送。"); nextSequence--; return false; }
            pending.Add(sequence, new Pending { Packets = packets, LastSent = Time.realtimeSinceStartup });
        }
        foreach (LScreenPacket packet in packets) Transmit(packet);
        return true;
    }

    // 使用无目标、无可靠序号的独立配置消息，使地面尚未握手时也能迁移端口。
    public void SendSettingsOffer(LScreenSettingsData data, int port, string address = null) {
        if (UDPSend.Instance == null) return;
        string text = Encode(new LScreenFrame { Kind = "SettingsOffer", Flow = "", Json = Encode(data) });
        int count = (text.Length + ChunkCharacters - 1) / ChunkCharacters;
        if (count < 1 || count > 128) return;
        long id = ++packetId;
        for (int i = 0; i < count; i++)
        {
            int length = Math.Min(ChunkCharacters, text.Length - i * ChunkCharacters);
            LScreenPacket packet = new LScreenPacket { Sender = bootId, Target = "", Id = id, Sequence = 0, Part = i, Count = count, Text = text.Substring(i * ChunkCharacters, length) };
            UDPSend.Instance.SendToPort(packet, port, address);
        }
    }

    private void Transmit(LScreenPacket packet) {
        if (UDPSend.Instance != null) UDPSend.Instance.TrySend(ClassEnum.LScreenPacket, packet);
    }

    public void ReceivePacket(LScreenPacket packet) {
        if (packet == null || string.IsNullOrEmpty(packet.Sender) || packet.Sender == bootId) return;
        if (!string.IsNullOrEmpty(packet.Target) && packet.Target != bootId) return;
        if (packet.Ack > 0)
        {
            if (packet.Sender == peerId) pending.Remove(packet.Ack);
            return;
        }
        if (packet.Count < 1 || packet.Count > 128 || packet.Part < 0 || packet.Part >= packet.Count || packet.Text == null || packet.Text.Length > ChunkCharacters) return;
        // 非握手消息必须来自已经确认的对端；重启前的旧包不能进入新会话。
        bool handshake = string.IsNullOrEmpty(packet.Target) && packet.Sequence == 0;
        if (!handshake && packet.Sender != peerId) return;
        if (packet.Sequence > 0 && packet.Sequence < expectedSequence) { Acknowledge(packet.Sequence); return; }
        string assemblyId = packet.Sender + ":" + packet.Id;
        if (!assemblies.TryGetValue(assemblyId, out Assembly assembly))
        {
            if (assemblies.Count >= 256) return;
            assembly = new Assembly { Parts = new string[packet.Count], Sequence = packet.Sequence, Created = Time.realtimeSinceStartup };
            assemblies.Add(assemblyId, assembly);
        }
        if (assembly.Parts.Length != packet.Count || assembly.Sequence != packet.Sequence) return;
        if (assembly.Parts[packet.Part] == null) { assembly.Parts[packet.Part] = packet.Text; assembly.Received++; }
        if (assembly.Received != packet.Count) return;
        assemblies.Remove(assemblyId);
        LScreenFrame frame;
        try { frame = Decode<LScreenFrame>(string.Concat(assembly.Parts)); }
        catch (Exception) { return; }
        if (frame == null || string.IsNullOrEmpty(frame.Kind)) return;
        if (handshake)
        {
            if (frame.Kind == "SettingsApplied")
            {
                LScreenSettingsData data = Decode<LScreenSettingsData>(frame.Json);
                if (data != null && data.Version == 1) Config.ProgramConfig.Instance.ConfirmFloorSettings(data);
                return;
            }
            if (frame.Kind != "Hello") return;
            string role = Decode<string>(frame.Json);
            if (role != "Floor") { Debug.LogWarning("墙面端只接受地面端的握手。"); return; }
            if (peerId != packet.Sender)
            {
                bool restarted = !string.IsNullOrEmpty(peerId);
                peerId = packet.Sender;
                pending.Clear();
                ordered.Clear();
                assemblies.Clear();
                nextSequence = 0;
                expectedSequence = 1;
                Config.ProgramConfig.Instance.RequestFloorSync();
                if (restarted) PeerRestarted?.Invoke();
            }
            return;
        }
        if (packet.Sequence == 0) { Deliver(frame); return; }
        if (packet.Sequence - expectedSequence > 256) return;
        Acknowledge(packet.Sequence);
        if (!ordered.ContainsKey(packet.Sequence)) ordered.Add(packet.Sequence, frame);
        while (ordered.TryGetValue(expectedSequence, out LScreenFrame next))
        {
            ordered.Remove(expectedSequence++);
            Deliver(next);
        }
    }

    private void Acknowledge(long sequence) {
        Transmit(new LScreenPacket { Sender = bootId, Target = peerId, Ack = sequence });
    }

    private void Deliver(LScreenFrame frame) {
        if (frame.Kind == "ClockPing") { Send("ClockPong", "", 0, frame.At, false, WallTime); return; }

        Received?.Invoke(frame);
    }

    private void Update() {
        float now = Time.realtimeSinceStartup;
        if (now >= nextHello && UDPSend.Instance != null && UDPSend.Instance.IsConnected)
        {
            nextHello = now + 0.5f;
            Send("Hello", "", 0, "Wall", false);
        }
        if (!Connected) return;

        foreach (Pending message in new List<Pending>(pending.Values))
        {
            if (now - message.LastSent < 0.25f) continue;
            message.LastSent = now;
            foreach (LScreenPacket packet in message.Packets) Transmit(packet);
        }
        if (now < nextCleanup) return;
        nextCleanup = now + 1f;
        foreach (string id in new List<string>(assemblies.Keys)) if (now - assemblies[id].Created > 5f) assemblies.Remove(id);
    }

    private void OnDestroy() { if (Instance == this) Instance = null; }
}
