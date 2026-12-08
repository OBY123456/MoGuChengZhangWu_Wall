using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Sirenix.OdinInspector;
using UnityEngine;

namespace Config
{
    [Serializable]
    public class ProgramData
    {
        public bool 是否显示鼠标 = true;
        public int 分辨率X = 1920;
        public int 分辨率Y = 1080;
        public PaymentModel 收费模式;
        public float 费用 = 0.01f;
        public int WallPort = 7061;
        public int FloorPort = 7060;
        public float GameDuration = 60f;
        public float QuestionDuration = 10f;
        // 历史地面端口用于重启后向仍在旧端口的地面发送配置。
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<int> FloorDiscoveryPorts = new List<int> { 7060 };
    }

    public enum PaymentModel { 免费模式, 付费模式 }

    [DefaultExecutionOrder(-11000)]
    public class ProgramConfig : MonoSingle<ProgramConfig>
    {
        public ProgramData programData = new ProgramData();
        // 统一访问入口；实际持久化到现有 programData，避免重复存储两套值。
        public int WallPort { get { return programData.WallPort; } }
        public int FloorPort { get { return programData.FloorPort; } }
        public float GameDuration { get { return programData.GameDuration; } }
        public float QuestionDuration { get { return programData.QuestionDuration; } }
        private const string File_name = "ProgramConfig.txt";
        private bool showSettings;
        private string wallPortText, floorPortText, gameDurationText, questionDurationText;
        private string message = "";
        private Rect windowRect = new Rect(410, 100, 1100, 1000);
        private GUIStyle settingsWindowStyle, settingsTitleStyle, settingsLabelStyle, settingsInputStyle, settingsButtonStyle, settingsStatusStyle;
        private Texture2D settingsWindowBackground;
        private string revision = Guid.NewGuid().ToString("N");
        private bool floorConfirmed;
        private float nextOffer;
        private string lastPeerIp;
        public bool FloorSettingsConfirmed { get { return floorConfirmed; } }
        public string ConfigPath { get { return AESEncryption.GetFilePath(File_name); } }

        protected override void Awake()
        {
            base.Awake();
            if (Instance != this) return;
            DontDestroyOnLoad(gameObject);
            try
            {
                string text = AESEncryption.ReadAllText(File_name);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    ProgramData loaded = JsonConvert.DeserializeObject<ProgramData>(text);
                    Validate(loaded);
                    NormalizeDiscoveryPorts(loaded);
                    programData = loaded;
                }
                else
                {
                    // 只迁移当前应用原先自己的配置，不读取共享根目录下的同名文件。
#if UNITY_STANDALONE_WIN
                    string legacyPath = System.IO.Path.Combine(Application.streamingAssetsPath, File_name);
#else
                    string legacyPath = System.IO.Path.Combine(Application.persistentDataPath, File_name);
#endif
                    if (File.Exists(legacyPath))
                    {
                        ProgramData loaded = FileHandle.DeserializeObject<ProgramData>(FileHandle.ReadAllText(legacyPath), true);
                        Validate(loaded);
                        NormalizeDiscoveryPorts(loaded);
                        programData = loaded;
                    }
                    Persist(programData);
                }
            }
            catch (Exception ex)
            {
                message = "读取配置失败，暂用当前默认值：" + ex.Message;
                Debug.LogWarning(message, this);
            }
            NormalizeDiscoveryPorts(programData);
            RefreshFields();
        }

        private void Start()
        {
            Screen.SetResolution(programData.分辨率X, programData.分辨率Y, FullScreenMode.FullScreenWindow);
        }

        public static void Validate(ProgramData data)
        {
            if (data == null) throw new ArgumentException("配置不能为空。");
            if (data.WallPort < 1 || data.WallPort > 65535 || data.FloorPort < 1 || data.FloorPort > 65535) throw new ArgumentException("端口必须是1～65535的整数。");
            if (float.IsNaN(data.GameDuration) || float.IsInfinity(data.GameDuration) || data.GameDuration < 1f) throw new ArgumentException("游戏总时长必须至少1秒。");
            if (float.IsNaN(data.QuestionDuration) || float.IsInfinity(data.QuestionDuration) || data.QuestionDuration < 1f) throw new ArgumentException("单题时长必须至少1秒。");
        }

        private static void NormalizeDiscoveryPorts(ProgramData data)
        {
            if (data == null) return;
            HashSet<int> seen = new HashSet<int>();
            List<int> ports = new List<int>();
            foreach (int port in data.FloorDiscoveryPorts ?? new List<int>())
            {
                if (port >= 1 && port <= 65535 && seen.Add(port)) ports.Add(port);
            }
            if (data.FloorPort >= 1 && data.FloorPort <= 65535 && seen.Add(data.FloorPort)) ports.Add(data.FloorPort);
            data.FloorDiscoveryPorts = ports;
        }

        private static void Persist(ProgramData data)
        {
            Validate(data);
            NormalizeDiscoveryPorts(data);
            AESEncryption.WriteAllText(File_name, JsonConvert.SerializeObject(data, Formatting.Indented));
        }

        [Button("保存")]
        public void SaveData()
        {
            ApplySettings(JsonConvert.DeserializeObject<ProgramData>(JsonConvert.SerializeObject(programData)));
        }

        private void ApplySettings(ProgramData candidate)
        {
            UDPReceive receiver = UDPReceive.Instance;
            UDPSend sender = UDPSend.Instance;
            int oldWallPort = receiver != null ? receiver.ListenPort : programData.WallPort;
            int oldFloorPort = sender != null ? sender.ServerPort : programData.FloorPort;
            try
            {
                Validate(candidate);
                if (candidate.FloorDiscoveryPorts == null) candidate.FloorDiscoveryPorts = new List<int>();
                if (!candidate.FloorDiscoveryPorts.Contains(oldFloorPort)) candidate.FloorDiscoveryPorts.Add(oldFloorPort);
                if (!candidate.FloorDiscoveryPorts.Contains(candidate.FloorPort)) candidate.FloorDiscoveryPorts.Add(candidate.FloorPort);
                NormalizeDiscoveryPorts(candidate);
                if (receiver != null && receiver.HasRecentClient) lastPeerIp = receiver.ConnectedClientIp;
                if (receiver != null && !receiver.RestartOnPort(candidate.WallPort)) throw new IOException("墙面新端口监听失败，已恢复原端口；请检查是否被占用。");
                if (sender != null && !sender.RestartOnPort(candidate.FloorPort)) throw new IOException("墙面发送Socket重启失败。");
                Persist(candidate);
                programData = candidate;
                revision = Guid.NewGuid().ToString("N");
                floorConfirmed = false;
                nextOffer = 0f;
                RefreshFields();
                message = "已保存，墙面UDP已重启。时长从下一局生效。";
            }
            catch (Exception ex)
            {
                if (receiver != null && receiver.ListenPort != oldWallPort) receiver.RestartOnPort(oldWallPort);
                if (sender != null) sender.RestartOnPort(oldFloorPort);
                message = "未能应用：" + ex.Message;
                Debug.LogWarning(message, this);
            }
        }

        private void RefreshFields()
        {
            wallPortText = programData.WallPort.ToString(CultureInfo.InvariantCulture);
            floorPortText = programData.FloorPort.ToString(CultureInfo.InvariantCulture);
            gameDurationText = programData.GameDuration.ToString(CultureInfo.InvariantCulture);
            questionDurationText = programData.QuestionDuration.ToString(CultureInfo.InvariantCulture);
        }

        public void RequestFloorSync()
        {
            floorConfirmed = false;
            nextOffer = 0f;
        }

        public void ConfirmFloorSettings(LScreenSettingsData data)
        {
            if (data == null || data.Revision != revision || data.WallPort != programData.WallPort || data.FloorPort != programData.FloorPort || data.GameDuration != programData.GameDuration || data.QuestionDuration != programData.QuestionDuration) return;
            floorConfirmed = true;
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.F5)) showSettings = !showSettings;
            if (floorConfirmed || Time.realtimeSinceStartup < nextOffer) return;
            LScreenLink link = LScreenLink.Instance;
            UDPSend sender = UDPSend.Instance;
            if (link == null || sender == null || !sender.IsReady) return;
            nextOffer = Time.realtimeSinceStartup + 1f;
            LScreenSettingsData data = new LScreenSettingsData { Revision = revision, WallPort = programData.WallPort, FloorPort = programData.FloorPort, GameDuration = programData.GameDuration, QuestionDuration = programData.QuestionDuration };
            HashSet<int> ports = new HashSet<int>(programData.FloorDiscoveryPorts ?? new List<int>());
            ports.Add(programData.FloorPort);
            foreach (int port in ports)
            {
                if (port < 1 || port > 65535) continue;
                link.SendSettingsOffer(data, port, lastPeerIp);
            }
        }

        private void OnGUI()
        {
            if (!showSettings) return;
            Matrix4x4 savedMatrix = GUI.matrix;
            Color savedColor = GUI.color;
            Color savedBackgroundColor = GUI.backgroundColor;
            Color savedContentColor = GUI.contentColor;
            try
            {
                float scale = Mathf.Min(Screen.width / 1920f, Screen.height / 1200f);
                if (scale <= 0f) return;
                EnsureSettingsStyles();
                GUI.color = Color.white;
                GUI.backgroundColor = Color.white;
                GUI.contentColor = Color.white;
                GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
                if (showSettings) windowRect = GUI.Window(GetInstanceID(), windowRect, DrawSettings, "", settingsWindowStyle);
            }
            finally
            {
                GUI.matrix = savedMatrix;
                GUI.color = savedColor;
                GUI.backgroundColor = savedBackgroundColor;
                GUI.contentColor = savedContentColor;
            }
        }

        private void EnsureSettingsStyles()
        {
            if (settingsWindowStyle != null) return;
            // 仅为本设置窗口创建样式，不修改共享GUI.skin或其他界面的默认字体。
            settingsWindowBackground = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            settingsWindowBackground.name = "SettingsWindowBackground";
            settingsWindowBackground.hideFlags = HideFlags.HideAndDontSave;
            settingsWindowBackground.SetPixel(0, 0, new Color(0.055f, 0.065f, 0.085f, 0.98f));
            settingsWindowBackground.Apply(false, true);
            settingsWindowStyle = new GUIStyle(GUI.skin.window) { padding = new RectOffset(36, 36, 24, 30), border = new RectOffset(0, 0, 0, 0) };
            GUIStyleState[] windowStates = { settingsWindowStyle.normal, settingsWindowStyle.hover, settingsWindowStyle.active, settingsWindowStyle.focused, settingsWindowStyle.onNormal, settingsWindowStyle.onHover, settingsWindowStyle.onActive, settingsWindowStyle.onFocused };
            foreach (GUIStyleState state in windowStates) state.background = settingsWindowBackground;
            settingsTitleStyle = new GUIStyle(GUI.skin.label) { fontSize = 36, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
            settingsLabelStyle = new GUIStyle(GUI.skin.label) { fontSize = 30, wordWrap = true, alignment = TextAnchor.MiddleLeft };
            settingsInputStyle = new GUIStyle(GUI.skin.textField) { fontSize = 34, alignment = TextAnchor.MiddleLeft, padding = new RectOffset(18, 18, 8, 8) };
            settingsButtonStyle = new GUIStyle(GUI.skin.button) { fontSize = 32, alignment = TextAnchor.MiddleCenter, padding = new RectOffset(20, 20, 12, 12) };
            settingsStatusStyle = new GUIStyle(GUI.skin.label) { fontSize = 28, wordWrap = true, alignment = TextAnchor.MiddleLeft };
            GUIStyle[] textStyles = { settingsTitleStyle, settingsLabelStyle, settingsInputStyle, settingsButtonStyle, settingsStatusStyle };
            foreach (GUIStyle style in textStyles) SetSettingsTextColor(style);
        }

        private static void SetSettingsTextColor(GUIStyle style)
        {
            GUIStyleState[] states = { style.normal, style.hover, style.active, style.focused, style.onNormal, style.onHover, style.onActive, style.onFocused };
            foreach (GUIStyleState state in states) state.textColor = Color.white;
        }

        private void OnDestroy()
        {
            if (settingsWindowBackground != null) Destroy(settingsWindowBackground);
        }

        private void DrawSettings(int id)
        {
            GUILayout.Space(16);
            DrawField("墙面监听端口（地面发送目标）", ref wallPortText);
            DrawField("地面监听端口（墙面发送目标）", ref floorPortText);
            DrawField("游戏总时长（秒，下一局生效）", ref gameDurationText);
            DrawField("题目切换时长（单题秒数，下一局生效）", ref questionDurationText);
            GUILayout.Label(floorConfirmed ? "地面配置已确认" : "等待地面确认配置（地面需接入新版协议）", settingsStatusStyle, GUILayout.MinHeight(74));
            GUILayout.Label(message, settingsStatusStyle, GUILayout.MinHeight(104));
            GUILayout.Space(8);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("确定", settingsButtonStyle, GUILayout.Height(72))) ConfirmFields();
            GUILayout.Space(20);
            if (GUILayout.Button("关闭", settingsButtonStyle, GUILayout.Height(72))) showSettings = false;
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, 1100, 80));
        }

        private void DrawField(string label, ref string value)
        {
            GUILayout.Label(label, settingsLabelStyle, GUILayout.Height(42));
            value = GUILayout.TextField(value ?? "", 12, settingsInputStyle, GUILayout.Height(64));
            GUILayout.Space(14);
        }

        private void ConfirmFields()
        {
            int wallPort, floorPort;
            float gameDuration, questionDuration;
            if (!int.TryParse(wallPortText, out wallPort) || !int.TryParse(floorPortText, out floorPort) || !float.TryParse(gameDurationText, NumberStyles.Float, CultureInfo.InvariantCulture, out gameDuration) || !float.TryParse(questionDurationText, NumberStyles.Float, CultureInfo.InvariantCulture, out questionDuration))
            {
                message = "端口请填写整数，时长请填写数字（小数点用.）。";
                return;
            }
            ProgramData candidate = JsonConvert.DeserializeObject<ProgramData>(JsonConvert.SerializeObject(programData));
            candidate.WallPort = wallPort;
            candidate.FloorPort = floorPort;
            candidate.GameDuration = gameDuration;
            candidate.QuestionDuration = questionDuration;
            ApplySettings(candidate);
        }
    }
}
