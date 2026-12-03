using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

[Serializable]
public class SceneData
{
    public string GameName;
    public string[] SceneName = new string[5];
    [Tooltip("主题地图预制体在 Resources 中的路径；留空使用 GameName。")]
    public string LevelMapPath;
}

[DefaultExecutionOrder(-8000)]
public class SceneControl : MonoBehaviour
{
    private static SceneControl instance;
    public static SceneControl Instance
    {
        get
        {
            if (instance != null) return instance;
            SceneControl existing = FindObjectOfType<SceneControl>();
            if (existing != null) return existing;
            if (hostCreationFailed) return null;
            GameObject prefab = Resources.Load<GameObject>(HostResourcePath);
            if (prefab == null || prefab.GetComponent<SceneControl>() == null)
            {
                hostCreationFailed = true;
                Debug.LogError("Resources/二级页面 预制体不存在，或根节点没有挂 SceneControl。");
                return null;
            }
            GameObject go = Instantiate(prefab);
            go.name = HostResourcePath;
            go.SetActive(true);
            SceneControl controller = go.GetComponent<SceneControl>();
            controller.enabled = true;
            return controller;
        }
    }

    public string HomeSceneName = "选择页";
    public List<SceneData> SceneDatas = new List<SceneData>();
    [Tooltip("承载主题地图的 Canvas 或其子节点；留空自动查找本预制体内的 Canvas。")]
    public RectTransform LevelMapParent;

    public bool IsLoading { get { return loading; } }
    public static bool IsReturningHome { get { return instance != null && instance.returningHome; } }
    public static bool IsTransitionInProgress { get { return instance != null && instance.loading; } }
    public SceneData CurrentGameData { get; private set; }
    public int CurrentLevelIndex { get; private set; } = -1;
    public string FlowId { get; private set; } = "";
    public int RoundId { get; private set; }
    public bool FloorVisualReady { get; private set; }
    public bool CanPlay { get { return LScreenLink.Instance != null && LScreenLink.Instance.Connected; } }

    private bool loading, returningHome, localReady, remoteReady, sceneReady, remoteSceneReady;
    private bool activationScheduled, prepareScheduled, startScheduled, startRequested;
    private double activationAt, prepareAt, startAt;
    private int transitionVersion, remoteVisualRevision = int.MinValue;
    private AsyncOperation operation;
    private LScreenLoadData destination;
    private Coroutine transition;
    private BaseGameManager activeManager;
    private Canvas mapCanvas;
    private LevelMapPanel currentMap;
    private const string HostResourcePath = "二级页面";
    private static bool hostCreationFailed;

    private void Awake()
    {
        if (instance != null && instance != this) { Destroy(gameObject); return; }
        instance = this;
        hostCreationFailed = false;
        if (transform.parent != null) transform.SetParent(null, true);
        DontDestroyOnLoad(gameObject);
        ResolveMapParent();
        // 这个常驻预制体只承载 Overlay UI，不参与游戏场景的相机或音频监听。
        foreach (Camera camera in GetComponentsInChildren<Camera>(true)) camera.enabled = false;
        foreach (AudioListener listener in GetComponentsInChildren<AudioListener>(true)) listener.enabled = false;
        if (LScreenLink.Instance != null)
        {
            LScreenLink.Instance.Received += OnMessage;
            LScreenLink.Instance.PeerRestarted += OnPeerRestarted;
        }
    }

    private void Start() {
        // 单独运行某个游戏场景时也走同步过场；正常从首页启动不触发。
        if (LScreenBuild.IsWall && !loading && TryFindGameScene(SceneManager.GetActiveScene().name, out SceneData data, out int level)) StartCoroutine(StartDirectScene(data, level));
    }

    private IEnumerator StartDirectScene(SceneData data, int level) {
        while (!CanPlay) yield return null;
        if (!loading && string.IsNullOrEmpty(FlowId)) RequestLevel(data, level);
    }

    public static bool TryRegisterGameManagerForStartup(BaseGameManager manager) {
        SceneControl controller = Instance;
        if (controller == null) return false;
        controller.activeManager = manager;
        return true;
    }

    public static void UnregisterGameManagerForStartup(BaseGameManager manager) {
        if (instance != null && instance.activeManager == manager) instance.activeManager = null;
    }

    public bool TryLoadFirstGameScene(string gameName)
    {
        if (!LScreenBuild.IsWall || loading || !CanPlay || SceneDatas == null) return false;
        SceneData found = SceneDatas.Find(data => data != null && data.GameName == gameName);
        return found != null && RequestLevel(found, 0);
    }

    public bool TryLoadNextGameScene() {
        if (!LScreenBuild.IsWall || loading || !CanPlay || CurrentGameData == null || CurrentGameData.SceneName == null) return false;
        int next = CurrentLevelIndex + 1;
        while (next < CurrentGameData.SceneName.Length && string.IsNullOrWhiteSpace(CurrentGameData.SceneName[next])) next++;
        return next >= CurrentGameData.SceneName.Length ? TryReturnHome() : RequestLevel(CurrentGameData, next);
    }

    private bool RequestLevel(SceneData game, int level) {
        if (game == null || game.SceneName == null || level < 0 || level >= game.SceneName.Length) return false;
        string sceneName = game.SceneName[level];
        string mapPath = string.IsNullOrWhiteSpace(game.LevelMapPath) ? game.GameName : game.LevelMapPath;
        if (!ResolveMapParent() || !CanLoadScene(sceneName) || !ValidateMapPrefab(mapPath)) return false;
        string flow = Guid.NewGuid().ToString("N");
        LScreenLoadData data = new LScreenLoadData { GameName = game.GameName, SceneName = sceneName, MapPath = mapPath, Level = level };
        if (!LScreenLink.Instance.Send("Load", flow, 0, data)) return false;
        BeginTransition(flow, data);
        return true;
    }

    public bool TryReturnHome() {
        if (!LScreenBuild.IsWall) return false;
        if (returningHome) return true;
        if (!CanPlay || !CanLoadScene(HomeSceneName)) return false;
        string flow = Guid.NewGuid().ToString("N");
        LScreenLoadData data = new LScreenLoadData { Home = true, SceneName = HomeSceneName, Level = -1 };
        if (!LScreenLink.Instance.Send("Load", flow, 0, data)) return false;
        BeginTransition(flow, data);
        return true;
    }

    public void LoadScene(string sceneName) { LoadGameScene(sceneName); }
    public void LoadGameScene(string sceneName) {
        if (sceneName == HomeSceneName) { TryReturnHome(); return; }
        if (LScreenBuild.IsWall && !loading && CanPlay && TryFindGameScene(sceneName, out SceneData game, out int level)) RequestLevel(game, level);
    }
    public void Back() { TryReturnHome(); }

    private void OnPeerRestarted() {
        // 对端进程重启后放弃旧题，双方重新回到首页，避免旧输入污染新局。
        if (LScreenBuild.IsWall) { returningHome = false; TryReturnHome(); }
    }

    private void OnMessage(LScreenFrame frame)
    {
        if (!LScreenBuild.IsWall || frame == null || frame.Flow != FlowId) return;
        if (frame.Kind == "HomeRequest" && frame.Round == RoundId) { TryReturnHome(); return; }
        if (frame.Kind == "TransitionReady" && loading && frame.Round == 0) remoteReady = true;
        if (frame.Kind == "SceneReady" && frame.Round == 0) remoteSceneReady = true;
        if (frame.Kind == "VisualReady" && frame.Round == RoundId)
        {
            remoteVisualRevision = LScreenLink.Decode<int>(frame.Json);
            FloorVisualReady = true;
        }
    }

    private void BeginTransition(string flow, LScreenLoadData data) {
        transitionVersion++;
        if (transition != null) StopCoroutine(transition);
        if (operation != null && !operation.isDone)
        {
            // Unity 不支持取消异步加载；先放行旧任务，随后顺序加载新目标。
            operation.allowSceneActivation = true;
        }
        FlowId = flow;
        RoundId = 0;
        destination = data;
        loading = true;
        returningHome = data.Home;
        localReady = remoteReady = sceneReady = remoteSceneReady = false;
        activationScheduled = prepareScheduled = startScheduled = startRequested = false;
        FloorVisualReady = false;
        remoteVisualRevision = int.MinValue;
        if (activeManager != null) activeManager.CancelForSceneExit();
        EndPanel.CancelForSceneExit();
        DestroyMap();
        transition = StartCoroutine(Transition(data, transitionVersion));
    }

    private IEnumerator Transition(LScreenLoadData data, int version)
    {
        AsyncOperation previous = operation;
        if (previous != null && !previous.isDone) yield return previous;
        if (version != transitionVersion) yield break;
        CurrentGameData = data.Home ? null : SceneDatas.Find(item => item != null && item.GameName == data.GameName);
        CurrentLevelIndex = data.Level;
        if (!data.Home && !CreateMap(data))
        {
            loading = false;
            transition = null;
            Debug.LogError("墙面二级地图创建失败，请检查预制体、Canvas 和 LevelMapPanel 配置。");
            TryReturnHome();
            yield break;
        }
        if (SceneManager.GetActiveScene().name == data.SceneName)
        {
            operation = null;
        }
        else
        {
            operation = SceneManager.LoadSceneAsync(data.SceneName, LoadSceneMode.Single);
            operation.allowSceneActivation = false;
        }
        while (version == transitionVersion)
        {
            bool loaded = operation == null || operation.progress >= 0.9f;
            bool visual = data.Home || (currentMap != null && !currentMap.IsAnimating);
            if (loaded && visual) break;
            yield return null;
        }
        if (version != transitionVersion) yield break;
        localReady = true;
        // 地面仍等待自己的加载动画、加载语音与场景预加载，然后回传 TransitionReady。
        while (version == transitionVersion && (!activationScheduled || LScreenLink.Instance.WallTime < activationAt || !CanPlay)) yield return null;
        if (version != transitionVersion) yield break;
        if (operation != null)
        {
            operation.allowSceneActivation = true;
            yield return operation;
        }
        if (version != transitionVersion) yield break;
        operation = null;
        yield return null;
        if (activeManager != null && activeManager.WasCancelledForSceneExit) activeManager.ResetForLScreenReplay();
        if (!data.Home && currentMap != null)
        {
            bool hidden = false;
            currentMap.Hide(() => hidden = true);
            while (!hidden && version == transitionVersion) yield return null;
            if (version != transitionVersion) yield break;
            DestroyMap();
        }
        if (version != transitionVersion) yield break;
        loading = false;
        returningHome = false;
        sceneReady = true;
        transition = null;
    }

    private void Update() {
        if (!CanPlay) return;
        if (LScreenBuild.IsWall && loading && localReady && remoteReady && !activationScheduled)
        {
            activationAt = LScreenLink.Instance.WallTime + 0.8d;
            if (LScreenLink.Instance.Send("Activate", FlowId, RoundId, null, true, activationAt)) activationScheduled = true;
        }
        if (LScreenBuild.IsWall && sceneReady && remoteSceneReady && destination != null && !destination.Home && RoundId == 0 && activeManager != null) SchedulePreparation();
        if (prepareScheduled && LScreenLink.Instance.WallTime >= prepareAt && activeManager != null && !loading)
        {
            prepareScheduled = false;
            activeManager.BeginReadyGoFromSceneControl();
        }
        if (LScreenBuild.IsWall && startRequested && !startScheduled) TryScheduleGameStart();
        if (startScheduled && LScreenLink.Instance.WallTime >= startAt && activeManager != null && !loading)
        {
            startScheduled = false;
            activeManager.BeginActualGame();
        }
    }

    private void SchedulePreparation() {
        int nextRound = RoundId + 1;
        double at = LScreenLink.Instance.WallTime + 0.4d;
        if (!LScreenLink.Instance.Send("Prepare", FlowId, nextRound, null, true, at)) return;
        RoundId = nextRound;
        prepareAt = at;
        prepareScheduled = true;
        FloorVisualReady = false;
        remoteVisualRevision = int.MinValue;
    }

    public void Replay() {
        if (!LScreenBuild.IsWall || loading || activeManager == null || !CanPlay) return;
        activeManager.ResetForLScreenReplay();
        SchedulePreparation();
    }

    public void ScheduleGameStart() {
        if (!LScreenBuild.IsWall) return;
        startRequested = true;
        TryScheduleGameStart();
    }

    private void TryScheduleGameStart() {
        if (!CanPlay || startScheduled || !startRequested) return;
        startAt = LScreenLink.Instance.WallTime + 0.6d;
        if (!LScreenLink.Instance.Send("Start", FlowId, RoundId, null, true, startAt)) return;
        startScheduled = true;
        startRequested = false;
    }

    // 保留公共游戏基类使用的接口；墙面只接收地面发来的 VisualReady。
    public bool ReportVisualReady(int revision) { return false; }

    public bool IsFloorReady(int revision) { return FloorVisualReady && remoteVisualRevision == revision; }

    private bool CreateMap(LScreenLoadData data)
    {
        if (!ResolveMapParent() || !ValidateMapPrefab(data.MapPath)) return false;
        DestroyMap();
        GameObject prefab = Resources.Load<GameObject>(data.MapPath);
        GameObject clone = Instantiate(prefab, LevelMapParent, false);
        currentMap = clone.GetComponent<LevelMapPanel>();
        clone.SetActive(true);
        currentMap.enabled = true;
        currentMap.SetProgress(data.Level + 1);
        return true;
    }

    private void DestroyMap()
    {
        if (currentMap == null) return;
        GameObject oldMap = currentMap.gameObject;
        currentMap = null;
        oldMap.SetActive(false);
        Destroy(oldMap);
    }

    private bool ResolveMapParent()
    {
        if (LevelMapParent == null)
        {
            mapCanvas = GetComponentInChildren<Canvas>(true);
            if (mapCanvas != null) LevelMapParent = mapCanvas.transform as RectTransform;
        }
        if (LevelMapParent == null || !LevelMapParent.IsChildOf(transform))
        {
            Debug.LogError("请把本预制体内的 Canvas 或其子节点绑定到 SceneControl.LevelMapParent。", this);
            return false;
        }
        Transform branch = LevelMapParent;
        while (branch != transform) { if (!branch.gameObject.activeSelf) branch.gameObject.SetActive(true); branch = branch.parent; }
        mapCanvas = LevelMapParent.GetComponentInParent<Canvas>();
        if (mapCanvas == null || !mapCanvas.transform.IsChildOf(transform))
        {
            Debug.LogError("二级地图的父节点必须属于本常驻预制体内的 Canvas。", this);
            return false;
        }
        if (!mapCanvas.gameObject.activeSelf) mapCanvas.gameObject.SetActive(true);
        mapCanvas.enabled = true;
        mapCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
        mapCanvas.sortingOrder = 30000;
        if (mapCanvas.GetComponent<GraphicRaycaster>() == null) mapCanvas.gameObject.AddComponent<GraphicRaycaster>();
        CanvasScaler scaler = mapCanvas.GetComponent<CanvasScaler>();
        if (scaler == null) scaler = mapCanvas.gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1200f);
        scaler.matchWidthOrHeight = 0.5f;
        return true;
    }

    private bool ValidateMapPrefab(string path)
    {
        GameObject prefab = string.IsNullOrWhiteSpace(path) ? null : Resources.Load<GameObject>(path);
        if (prefab != null && prefab.GetComponent<LevelMapPanel>() != null && prefab.GetComponent<SceneControl>() == null) return true;
        Debug.LogError("主题地图预制体必须在根节点挂 LevelMapPanel，不能把外层二级页面宿主当作主题地图：" + path, this);
        return false;
    }

    private bool CanLoadScene(string sceneName) {
        bool valid = !string.IsNullOrWhiteSpace(sceneName) && Application.CanStreamedLevelBeLoaded(sceneName);
        if (!valid) Debug.LogError("场景未加入 Build Settings：" + sceneName);
        return valid;
    }

    private bool TryFindGameScene(string name, out SceneData game, out int level) {
        game = null;
        level = -1;
        if (SceneDatas == null) return false;
        foreach (SceneData data in SceneDatas)
        {
            if (data == null || data.SceneName == null) continue;
            int index = Array.IndexOf(data.SceneName, name);
            if (index < 0) continue;
            game = data;
            level = index;
            return true;
        }
        return false;
    }

    private void OnDestroy() {
        if (instance != this) return;
        if (LScreenLink.Instance != null) { LScreenLink.Instance.Received -= OnMessage; LScreenLink.Instance.PeerRestarted -= OnPeerRestarted; }
        DestroyMap();
        instance = null;
    }
}
