using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Runs the collection task:
///   WaitingForStart   -> nothing in the room; StartRound() begins (for now: Y button / T key,
///                        later: the "Begin" button of the start menu)
///   Collecting        -> items appear; each one collected is logged
///   ReturningToCenter -> all items collected; a finish pad appears in the centre of the room
///   Finished          -> participant stepped onto the finish pad; summary is shown
///
/// The logger keeps recording until the participant reaches the finish pad. An "all_collected"
/// event marks the moment the last item was picked up, so collection time and return time can be
/// separated in the analysis.
///
/// Item positions are in PLAY-AREA coordinates (metres, origin = floor centre, +Z = North wall),
/// so they follow the room when you recenter. Same layout in both conditions.
///
/// Experimenter controls:  Y (left) = start round,  X (left) = switch condition between rounds,
///                         B (right) = abort round.
/// </summary>
public class RoundManager : MonoBehaviour
{
    public enum State { WaitingForStart, Collecting, ReturningToCenter, Finished }

    [Header("References")]
    public PlayArea playArea;
    public BodyTracker tracker;
    public SessionLogger logger;
    public Collectable collectablePrefab;

    [Header("Item layout (play-area local, metres)")]
    [Tooltip("Leave empty to auto-generate from the room size. Right-click the component > Generate default layout to edit by hand.")]
    public List<Vector3> itemPositions = new List<Vector3>();
    [Tooltip("Items closer than this to a wall are labelled '_wall' in the logs.")]
    public float nearWallThreshold = 0.45f;

    [Header("Finish pad (centre of the room)")]
    public Material padMaterial;
    public float padRadius = 0.3f;

    [Header("Round")]
    [Tooltip("Round ends (as not completed) after this many seconds. 0 = no limit.")]
    public float maxRoundDuration = 180f;
    [Tooltip("Show the collision count to the participant (nice for the demo; consider hiding it in the real study).")]
    public bool showCollisionsToParticipant = true;
    [Tooltip("Debug: show the current closest distance to a wall on the wrist HUD (useful for the demo and for tuning).")]
    public bool showDistanceOnHud = true;

    [Header("UI (optional, TextMeshPro 3D texts)")]
    [Tooltip("Small text on the wrist: items, time.")]
    public TMP_Text hudText;
    [Tooltip("Big text above the centre of the room: instructions and end-of-round summary.")]
    public TMP_Text messageText;

    [Header("Experimenter controls")]
    public InputActionProperty startRoundAction = new InputActionProperty(
        new InputAction("StartRound", InputActionType.Button, "<XRController>{LeftHand}/secondaryButton"));
    public InputActionProperty switchConditionAction = new InputActionProperty(
        new InputAction("SwitchCondition", InputActionType.Button, "<XRController>{LeftHand}/primaryButton"));
    public InputActionProperty abortRoundAction = new InputActionProperty(
        new InputAction("AbortRound", InputActionType.Button, "<XRController>{RightHand}/secondaryButton"));

    public State CurrentState { get; private set; } = State.WaitingForStart;
    public bool IsRoundActive => CurrentState == State.Collecting || CurrentState == State.ReturningToCenter;
    public int ItemsTotal { get; private set; }
    public int ItemsCollected => ItemsTotal - activeItems.Count;

    readonly List<Collectable> activeItems = new List<Collectable>();
    GameObject pad;
    string lastSummary = "";

    // ------------------------------------------------------------------ lifecycle

    void Awake()
    {
        if (playArea == null) playArea = FindAnyObjectByType<PlayArea>();
        if (tracker == null) tracker = FindAnyObjectByType<BodyTracker>();
        if (logger == null) logger = FindAnyObjectByType<SessionLogger>();

        if (logger != null) logger.enableTestControls = false; // this script drives the rounds now
        if (itemPositions.Count == 0) GenerateDefaultLayout();
    }

    void Start()
    {
        CreatePad();
        pad.SetActive(false);
        if (hudText != null) hudText.text = "";
        UpdateWaitingMessage();
    }

    void OnEnable()
    {
        Bind(startRoundAction, OnStartRound);
        Bind(switchConditionAction, OnSwitchCondition);
        Bind(abortRoundAction, OnAbort);
    }

    void OnDisable()
    {
        Unbind(startRoundAction, OnStartRound);
        Unbind(switchConditionAction, OnSwitchCondition);
        Unbind(abortRoundAction, OnAbort);
    }

    void Update()
    {
#if UNITY_EDITOR
        if (Keyboard.current != null)
        {
            if (Keyboard.current.tKey.wasPressedThisFrame) StartRound();
            if (Keyboard.current.cKey.wasPressedThisFrame) SwitchCondition();
            if (Keyboard.current.bKey.wasPressedThisFrame) AbortRound();
        }
#endif
        if (!IsRoundActive) return;

        UpdateHud();

        if (CurrentState == State.ReturningToCenter && IsHeadOnPad())
        {
            FinishRound(completed: true);
            return;
        }

        float t = logger != null ? logger.RoundTime : 0f;
        if (maxRoundDuration > 0f && t >= maxRoundDuration) FinishRound(completed: false);
    }

    void UpdateHud()
    {
        if (hudText == null) return;

        float t = logger != null ? logger.RoundTime : 0f;
        string hud = CurrentState == State.ReturningToCenter
            ? $"Return to the centre\n{FormatTime(t)}"
            : $"Items {ItemsCollected}/{ItemsTotal}\n{FormatTime(t)}";
        if (showCollisionsToParticipant && logger != null && logger.Current != null)
            hud += $"\nCollisions {logger.Current.TotalCollisions}";
        if (showDistanceOnHud && tracker != null)
            hud += $"\nWall {tracker.MinDistance * 100f:F0} cm";
        hudText.text = hud;
    }

    // ------------------------------------------------------------------ round control

    /// <summary>Starts a round. Later this is what the start menu's "Begin" button calls.</summary>
    public void StartRound()
    {
        if (IsRoundActive) return;
        if (collectablePrefab == null) { Debug.LogError("[RoundManager] No collectable prefab assigned."); return; }

        ClearItems();
        for (int i = 0; i < itemPositions.Count; i++)
        {
            var item = Instantiate(collectablePrefab, playArea.transform);
            item.transform.localPosition = itemPositions[i];
            item.SlotIndex = i;
            item.IsNearWall = DistanceToWallLocal(itemPositions[i]) < nearWallThreshold;
            item.name = $"Item_{i:00}" + (item.IsNearWall ? "_wall" : "");
            item.Collected += OnItemCollected;
            activeItems.Add(item);
        }
        ItemsTotal = activeItems.Count;

        CurrentState = State.Collecting;
        if (pad != null) pad.SetActive(false);
        SetMessage("");

        logger?.StartRound();
    }

    public void AbortRound()
    {
        if (IsRoundActive) FinishRound(completed: false);
    }

    void OnItemCollected(Collectable item)
    {
        item.Collected -= OnItemCollected;
        activeItems.Remove(item);
        logger?.NotifyCollected(item.name);

        if (activeItems.Count == 0) BeginReturnToCenter();
    }

    void BeginReturnToCenter()
    {
        CurrentState = State.ReturningToCenter;
        logger?.LogEvent("all_collected");
        if (pad != null) pad.SetActive(true);
        SetMessage("All items collected!\nReturn to the centre of the room");
    }

    void FinishRound(bool completed)
    {
        if (!IsRoundActive) return;
        CurrentState = State.Finished;

        ClearItems();
        logger?.EndRound(completed);

        var s = logger != null ? logger.Current : null;
        lastSummary = completed ? "Round complete!" : "Round stopped";
        if (s != null)
        {
            lastSummary += $"\nTime {FormatTime(s.Duration)}\nItems {s.ItemsCollected}/{ItemsTotal}";
            if (showCollisionsToParticipant) lastSummary += $"\nCollisions {s.TotalCollisions}";
        }

        if (hudText != null) hudText.text = "";
        if (pad != null) pad.SetActive(false);
        SetMessage(lastSummary);
    }

    void ClearItems()
    {
        foreach (var item in activeItems)
        {
            if (item == null) continue;
            item.Collected -= OnItemCollected;
            Destroy(item.gameObject);
        }
        activeItems.Clear();
    }

    // ------------------------------------------------------------------ experimenter

    public void SwitchCondition()
    {
        if (IsRoundActive || logger == null) return;
        logger.ToggleCondition();
        if (CurrentState == State.WaitingForStart) UpdateWaitingMessage();
        else SetMessage(lastSummary + $"\n\n<size=60%>Next: [{logger.condition}]</size>");
    }

    void OnStartRound(InputAction.CallbackContext _) => StartRound();
    void OnSwitchCondition(InputAction.CallbackContext _) => SwitchCondition();
    void OnAbort(InputAction.CallbackContext _) => AbortRound();

    // ------------------------------------------------------------------ finish pad

    void CreatePad()
    {
        pad = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        pad.name = "FinishPad";
        Destroy(pad.GetComponent<Collider>());
        pad.transform.SetParent(playArea.transform, false);
        pad.transform.localPosition = new Vector3(0f, 0.005f, 0f);
        pad.transform.localScale = new Vector3(padRadius * 2f, 0.005f, padRadius * 2f); // cylinder is 2 m tall at scale 1
        if (padMaterial != null) pad.GetComponent<MeshRenderer>().sharedMaterial = padMaterial;
    }

    bool IsHeadOnPad()
    {
        if (tracker == null || tracker.head == null) return false;
        Vector3 local = playArea.transform.InverseTransformPoint(tracker.head.position);
        return new Vector2(local.x, local.z).magnitude < padRadius;
    }

    void UpdateWaitingMessage()
    {
        string cond = logger != null ? logger.condition.ToString() : "?";
        SetMessage($"Collect all the floating objects.\nTry not to touch the walls.\n<size=60%>[{cond}]</size>");
    }

    void SetMessage(string text)
    {
        if (messageText != null && messageText.text != text) messageText.text = text;
    }

    // ------------------------------------------------------------------ layout

    float DistanceToWallLocal(Vector3 p) =>
        Mathf.Min(playArea.width * 0.5f - Mathf.Abs(p.x), playArea.depth * 0.5f - Mathf.Abs(p.z));

    /// <summary>
    /// 9 items: 6 near walls/corners (25-35 cm from the wall), 3 in the interior.
    /// Heights vary between 0.9 m and 1.5 m so people have to reach.
    /// </summary>
    [ContextMenu("Generate default layout")]
    public void GenerateDefaultLayout()
    {
        if (playArea == null) playArea = FindAnyObjectByType<PlayArea>();
        if (playArea == null) { Debug.LogError("[RoundManager] Assign the PlayArea first."); return; }

        float hw = playArea.width * 0.5f, hd = playArea.depth * 0.5f;
        itemPositions = new List<Vector3>
        {
            // near walls
            new Vector3( 0.35f * hw, 1.30f,  hd - 0.25f),   // North
            new Vector3( hw - 0.30f, 1.00f, -0.30f * hd),   // East
            new Vector3(-0.40f * hw, 1.50f, -hd + 0.35f),   // South
            new Vector3(-hw + 0.25f, 1.10f,  0.40f * hd),   // West
            // near corners
            new Vector3( hw - 0.35f, 1.40f,  hd - 0.35f),   // North-East
            new Vector3(-hw + 0.35f, 0.90f, -hd + 0.30f),   // South-West
            // interior (outside the finish pad)
            new Vector3(-0.35f * hw, 1.20f,  0.30f * hd),
            new Vector3( 0.40f * hw, 1.00f, -0.15f * hd),
            new Vector3( 0.00f,      1.40f, -0.45f * hd),
        };
    }

    void OnDrawGizmosSelected()
    {
        if (playArea == null) return;
        Gizmos.matrix = playArea.transform.localToWorldMatrix;
        foreach (var p in itemPositions)
        {
            Gizmos.color = DistanceToWallLocal(p) < nearWallThreshold ? Color.red : Color.yellow;
            Gizmos.DrawWireSphere(p, 0.06f);
            Gizmos.DrawLine(p, new Vector3(p.x, 0f, p.z));
        }
        Gizmos.color = Color.green;
        Gizmos.DrawWireSphere(Vector3.zero, padRadius);
    }

    // ------------------------------------------------------------------ helpers

    static string FormatTime(float seconds)
    {
        int s = Mathf.FloorToInt(seconds);
        return $"{s / 60}:{s % 60:00}";
    }

    static void Bind(InputActionProperty prop, System.Action<InputAction.CallbackContext> handler)
    {
        var a = prop.action;
        if (a == null) return;
        a.performed += handler;
        a.Enable();
    }

    static void Unbind(InputActionProperty prop, System.Action<InputAction.CallbackContext> handler)
    {
        var a = prop.action;
        if (a == null) return;
        a.performed -= handler;
        if (prop.reference == null) a.Disable();
    }
}