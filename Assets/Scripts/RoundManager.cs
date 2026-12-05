using System.Collections;
using System.Collections.Generic;
using TMPro;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactors;
using UnityEngine.XR.Interaction.Toolkit.Interactors.Casters;

/// <summary>
/// Runs the whole test for one participant:
///
///   EnterId        dark screen, participant types their ID on the keypad, presses Start
///                  -> condition order: ID ending in an even digit = Deforming, then Static
///                                      ID ending in an odd digit  = Static, then Deforming
///   (Practice)     optional first round with a few items in the middle of the room only, so the
///                  participant learns walking/collecting without ever approaching a wall.
///                  Not recorded as a round (only practice_start / practice_end events), no questionnaire.
///   Instructions   dark screen with objective + controls, "Begin" button
///   Collecting     room appears with the items already spawned; HUD shows "Items x/y"
///   ReturningToCenter  all items collected; green finish pad in the centre; HUD "Return to the centre"
///   Questionnaire  dark screen: remove the headset and fill in the post-condition questionnaire,
///                  "Continue" button -> Instructions for the next condition
///                  (after the last condition the button goes back to EnterId for a new participant)
///
/// During a round the participant has no controls besides collecting: no menu, no condition switch,
/// no respawn. The room can be recentred at any time (A button / R key); each recentre is logged as a
/// "recentered" event, because positions logged before and after it are relative to a moved room.
/// The controllers' far ray is only active in the menus (to press buttons).
///
/// Item positions are in PLAY-AREA coordinates (metres, origin = floor centre, +Z = North wall),
/// so they follow the room's calibration. Same layout in both conditions.
///
/// Editor shortcuts: number keys / Backspace = keypad, Enter = press the current screen's button,
///                   B = abort the current round.
/// </summary>
public class RoundManager : MonoBehaviour
{
    public enum State { EnterId, Instructions, Collecting, ReturningToCenter, Questionnaire }

    [Header("References")]
    public PlayArea playArea;
    public BodyTracker tracker;
    public SessionLogger logger;
    public Collectable collectablePrefab;
    [Tooltip("Near-Far Interactors of both controllers. Their far ray is on in the menus (to press buttons) " +
             "and off during rounds (items must be reached by hand). Found automatically if empty.")]
    public NearFarInteractor[] handInteractors;

    [Header("Hand reach")]
    [Tooltip("Turn off the controllers' Poke Interactors (the small teardrop pointer ~10 cm in front of each " +
             "controller). Not needed here (menus use the ray) and it lets people touch items without reaching.")]
    public bool disablePokeInteractors = true;
    [Tooltip("Radius (m) of the grab sphere around each controller. The starter rig uses 0.10, which grabs items " +
             "a hand's width away. Smaller = the hand really has to be at the object. 0 = keep the rig's value.")]
    [Range(0f, 0.15f)] public float handGrabRadius = 0.05f;

    [Header("Item layout (play-area local, metres)")]
    [Tooltip("Show one item at a time, in list order; the next appears when the current one is collected. " +
             "Every near-wall item then gives one clean, separate approach in the data.")]
    public bool spawnOneAtATime = true;
    [Tooltip("Off (recommended): both layouts are generated from the room size every time the app starts. " +
             "On: use the two position lists below exactly as they are (edit them by hand).")]
    public bool useCustomLayout = false;
    [Tooltip("Round item positions, in the order they appear. Generated from the room size unless 'Use Custom Layout' is on. " +
             "Right-click the component > Generate default layout to see / edit them.")]
    public List<Vector3> itemPositions = new List<Vector3>();
    [Tooltip("Items closer than this to a wall are labelled '_wall' in the logs.")]
    public float nearWallThreshold = 0.45f;

    [Header("Finish pad (centre of the room)")]
    public Material padMaterial;
    public float padRadius = 0.3f;

    [Header("Round")]
    [Tooltip("Round ends (as not completed) after this many seconds. 0 = no limit.")]
    public float maxRoundDuration = 180f;
    [Tooltip("Recenter the room on the participant's head when they press Begin. Off by default: the room should " +
             "stay aligned with the physical lab, so calibrate once with A on the ID screen instead.")]
    public bool recenterOnBegin = false;

    [Header("Practice round (not recorded)")]
    [Tooltip("Run a short practice round before the first condition, with items only in the middle of the room.")]
    public bool includePracticeRound = true;
    [Tooltip("Practice item positions, in the order they appear (play-area local, metres). Kept well away from " +
             "the walls and at easy heights (cyan in the Scene view), so the practice never shows how the wall behaves.")]
    public List<Vector3> practiceItemPositions = new List<Vector3>();

    [Header("Menu (one world-space canvas with three panels)")]
    public Canvas menuCanvas;
    [Tooltip("How far in front of the user the menu appears (metres).")]
    public float menuDistance = 1.2f;

    [Space]
    public GameObject idPanel;
    public NumericKeypad idKeypad;
    public Button idStartButton;
    public TMP_Text idErrorText;

    [Space]
    public GameObject instructionsPanel;
    public TMP_Text instructionsText;
    public Button beginButton;

    [Space]
    public GameObject questionnairePanel;
    public TMP_Text questionnaireText;
    public Button continueButton;
    public TMP_Text continueButtonLabel;

    [Header("HUD (head-locked)")]
    [Tooltip("'Items 3/9' while collecting, 'Return to the centre' afterwards.")]
    public TMP_Text hudText;
    [Tooltip("Object hidden whenever no round is running (menus). Defaults to the canvas that contains the HUD text.")]
    public GameObject hudRoot;
    [Tooltip("Draw the HUD on top of everything, so walls closer than the HUD never hide it.")]
    public bool hudDrawOnTopOfWalls = true;

    [Header("Environment")]
    [Tooltip("Background colour while a menu is shown (the room is hidden).")]
    public Color menuBackground = Color.black;

    // ------------------------------------------------------------------ public state

    public const int TotalRounds = 2;

    public State CurrentState { get; private set; } = State.EnterId;
    public bool IsRoundActive => CurrentState == State.Collecting || CurrentState == State.ReturningToCenter;
    public string ParticipantId { get; private set; } = "";
    public Condition[] ConditionOrder { get; private set; }
    public int RoundNumber { get; private set; }               // 1-based (during practice: the round that comes next)
    public bool IsPractice { get; private set; }
    /// <summary>During practice the walls behave as static (and items stay away from them anyway).</summary>
    public Condition CurrentCondition => IsPractice ? Condition.C1_Static : ConditionOrder[RoundNumber - 1];
    public int ItemsTotal { get; private set; }
    public int ItemsCollected { get; private set; }

    /// <summary>Name shown to the participant for each condition.</summary>
    public static string DisplayName(Condition c) =>
        c == Condition.C1_Static ? "Static Walls" : "Deforming Walls";

    /// <summary>Even last digit -> Deforming first. Odd -> Static first.</summary>
    public static Condition[] OrderFor(string id)
    {
        int lastDigit = id[id.Length - 1] - '0';
        return lastDigit % 2 == 0
            ? new[] { Condition.C2_Ripple, Condition.C1_Static }
            : new[] { Condition.C1_Static, Condition.C2_Ripple };
    }

    // ------------------------------------------------------------------ private

    readonly List<Collectable> activeItems = new List<Collectable>();
    List<Vector3> currentPositions = new List<Vector3>();
    int nextItemIndex;
    GameObject pad;
    Camera cam;
    CameraClearFlags originalClearFlags;
    Color originalBackground;

    // ------------------------------------------------------------------ lifecycle

    void Awake()
    {
        if (playArea == null) playArea = FindAnyObjectByType<PlayArea>();
        if (tracker == null) tracker = FindAnyObjectByType<BodyTracker>();
        if (logger == null) logger = FindAnyObjectByType<SessionLogger>();

        var origin = FindAnyObjectByType<XROrigin>();
        if ((handInteractors == null || handInteractors.Length == 0) && origin != null)
            handInteractors = origin.GetComponentsInChildren<NearFarInteractor>(true);
        ConfigureHandReach(origin);

        // Recentring is allowed at any point of the test (A button / R key in the editor).
        playArea.allowManualRecenter = true;
        playArea.Recentered += OnRoomRecentered;

        cam = tracker != null && tracker.head != null ? tracker.head.GetComponent<Camera>() : Camera.main;
        if (cam != null) { originalClearFlags = cam.clearFlags; originalBackground = cam.backgroundColor; }

        if (hudRoot == null && hudText != null)
        {
            var hudCanvas = hudText.GetComponentInParent<Canvas>(true);
            hudRoot = hudCanvas != null ? hudCanvas.rootCanvas.gameObject : hudText.gameObject;
        }
        if (hudDrawOnTopOfWalls && hudRoot != null && hudRoot.GetComponent<HudAlwaysOnTop>() == null)
            hudRoot.AddComponent<HudAlwaysOnTop>();

        if (!useCustomLayout || itemPositions.Count == 0) GenerateDefaultLayout();
        if (!useCustomLayout || practiceItemPositions.Count == 0) GenerateDefaultPracticeLayout();

        if (idStartButton != null) idStartButton.onClick.AddListener(SubmitId);
        if (beginButton != null) beginButton.onClick.AddListener(BeginRound);
        if (continueButton != null) continueButton.onClick.AddListener(ContinueAfterQuestionnaire);
    }

    IEnumerator Start()
    {
        CreatePad();
        pad.SetActive(false);
        SetHudVisible(false);
        ShowMenu(null);       // hide everything until we know where the user's head is
        SetRoomVisible(false);
        yield return WaitForHeadTracking();
        ShowEnterId();
    }

    /// <summary>
    /// On the headset, the first frames often have no head pose yet (camera still at the floor origin),
    /// which would place the first menu on the floor. Wait until the head is actually tracked.
    /// </summary>
    IEnumerator WaitForHeadTracking()
    {
        Transform head = tracker != null && tracker.head != null ? tracker.head : (cam != null ? cam.transform : null);
        float waited = 0f;
        while (head != null && head.localPosition.sqrMagnitude < 1e-6f && waited < 5f)
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }
        yield return null; // one more frame so the pose has settled
    }

    void Update()
    {
#if UNITY_EDITOR
        var kb = Keyboard.current;
        if (kb != null)
        {
            if (kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) PressCurrentButton();
            if (kb.bKey.wasPressedThisFrame) AbortRound();
        }
#endif
        if (!IsRoundActive) return;

        UpdateHud();

        if (CurrentState == State.ReturningToCenter && IsHeadOnPad())
        {
            EndRound(completed: true);
            return;
        }

        float t = logger != null ? logger.RoundTime : 0f;
        if (!IsPractice && maxRoundDuration > 0f && t >= maxRoundDuration) EndRound(completed: false);
    }

    // ------------------------------------------------------------------ screens

    void ShowEnterId()
    {
        CurrentState = State.EnterId;
        ParticipantId = "";
        RoundNumber = 0;
        IsPractice = false;
        if (idKeypad != null) idKeypad.Clear();
        if (idErrorText != null) idErrorText.text = "";
        ShowMenu(idPanel);
    }

    /// <summary>Start button on the ID screen.</summary>
    public void SubmitId()
    {
        if (CurrentState != State.EnterId) return;

        string id = idKeypad != null ? idKeypad.Value : "";
        if (string.IsNullOrEmpty(id))
        {
            if (idErrorText != null) idErrorText.text = "Please enter your participant number";
            return;
        }

        ParticipantId = id;
        ConditionOrder = OrderFor(id);
        RoundNumber = 1;
        IsPractice = includePracticeRound && practiceItemPositions.Count > 0;
        logger?.BeginSession(id, $"order={ConditionOrder[0]};{ConditionOrder[1]}");
        ShowInstructions();
    }

    void ShowInstructions()
    {
        CurrentState = State.Instructions;
        logger?.SetCondition(CurrentCondition);
        if (instructionsText != null) instructionsText.text = BuildInstructions();
        ShowMenu(instructionsPanel);
    }

    void ShowQuestionnaire()
    {
        CurrentState = State.Questionnaire;
        bool last = RoundNumber >= TotalRounds;

        if (questionnaireText != null)
        {
            questionnaireText.text =
                $"<b>Round {RoundNumber} of {TotalRounds} complete</b>\n\n" +
                "Please remove the headset and fill in the\n" +
                $"questionnaire for <b>round {RoundNumber}</b>.\n\n" +
                (last
                    ? "This was the last round. Thank you for participating!"
                    : "When you are done, put the headset back on\nand press Continue.");
        }
        if (continueButtonLabel != null) continueButtonLabel.text = last ? "Back to main menu" : "Continue";

        logger?.LogEvent("questionnaire_shown");
        ShowMenu(questionnairePanel);
    }

    /// <summary>Continue button on the questionnaire screen.</summary>
    public void ContinueAfterQuestionnaire()
    {
        if (CurrentState != State.Questionnaire) return;
        logger?.LogEvent("questionnaire_continue");

        if (RoundNumber >= TotalRounds)
        {
            logger?.EndSession();
            ShowEnterId();
        }
        else
        {
            RoundNumber++;
            ShowInstructions();
        }
    }

    string BuildInstructions()
    {
        bool touch = collectablePrefab != null && collectablePrefab.collectOn == Collectable.CollectTrigger.Touch;
        string collectHow = touch
            ? "Reach an object with your hand to collect it"
            : "Reach an object with your hand and press the\n<b>grip</b> button (side of the controller) to collect it";

        string header = IsPractice
            ? "<size=120%><b><color=#7FB2FF>Practice round</color></b></size>\n" +
              "<size=85%>Get used to walking around and collecting objects.\nThis round is not recorded.</size>\n\n"
            : $"<size=80%>Round {RoundNumber} of {TotalRounds}</size>\n" +
              $"<size=90%>This round: <b><color=#7FB2FF>{DisplayName(CurrentCondition)}</color></b></size>\n\n";

        return
            header +
            "<size=130%><b>Collect all the blue objects</b></size>\n\n" +
            "• Walk around the room\n" +
            $"• {collectHow}\n" +
            "• Try <b>not</b> to touch the walls\n" +
            "• When you have them all, return to the\n<color=#3CDC64>green circle</color> in the centre\n\n" +
            "<size=80%>Point at the button and pull the <b>trigger</b> to begin.</size>";
    }

    /// <summary>Shows one menu panel (or none) in front of the user, with the room hidden.</summary>
    void ShowMenu(GameObject panel)
    {
        if (idPanel != null) idPanel.SetActive(panel == idPanel);
        if (instructionsPanel != null) instructionsPanel.SetActive(panel == instructionsPanel);
        if (questionnairePanel != null) questionnairePanel.SetActive(panel == questionnairePanel);

        bool menuOpen = panel != null;
        if (menuOpen) SetHudVisible(false);
        if (menuCanvas != null)
        {
            menuCanvas.gameObject.SetActive(menuOpen);
            if (menuOpen) PlaceMenuInFrontOfUser();
        }
        SetFarRay(menuOpen);
        if (menuOpen) SetRoomVisible(false);
    }

    void PlaceMenuInFrontOfUser()
    {
        Transform head = tracker != null && tracker.head != null ? tracker.head : (cam != null ? cam.transform : null);
        if (head == null) return;

        Vector3 fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
        fwd.Normalize();

        menuCanvas.transform.SetPositionAndRotation(head.position + fwd * menuDistance, Quaternion.LookRotation(fwd));
    }

    /// <summary>After a recentre: log it, and bring an open menu back in front of the user.</summary>
    void OnRoomRecentered()
    {
        logger?.LogEvent("recentered");
        if (menuCanvas != null && menuCanvas.gameObject.activeSelf) PlaceMenuInFrontOfUser();
    }

    void OnDestroy()
    {
        if (playArea != null) playArea.Recentered -= OnRoomRecentered;
    }

    void PressCurrentButton()
    {
        switch (CurrentState)
        {
            case State.EnterId: SubmitId(); break;
            case State.Instructions: BeginRound(); break;
            case State.Questionnaire: ContinueAfterQuestionnaire(); break;
        }
    }

    // ------------------------------------------------------------------ round

    /// <summary>Begin button on the instructions screen: room appears with the items already in place.</summary>
    public void BeginRound()
    {
        if (CurrentState != State.Instructions) return;
        if (collectablePrefab == null) { Debug.LogError("[RoundManager] No collectable prefab assigned."); return; }

        if (recenterOnBegin) playArea.Recenter();

        ShowMenu(null);
        SetRoomVisible(true);

        ClearItems();
        currentPositions = IsPractice ? practiceItemPositions : itemPositions;
        nextItemIndex = 0;
        ItemsCollected = 0;
        ItemsTotal = currentPositions.Count;

        CurrentState = State.Collecting;
        logger?.SetCondition(CurrentCondition);
        if (IsPractice) logger?.LogEvent("practice_start");
        else logger?.StartRound();

        // Spawn after the round has started, so "item_shown" events carry the right round time.
        if (spawnOneAtATime) SpawnNextItem();
        else while (nextItemIndex < currentPositions.Count) SpawnNextItem();

        UpdateHud();
        SetHudVisible(true);
    }

    void SpawnNextItem()
    {
        int i = nextItemIndex++;
        Vector3 pos = currentPositions[i];

        var item = Instantiate(collectablePrefab, playArea.transform);
        item.transform.localPosition = pos;
        item.SlotIndex = i;
        item.IsNearWall = DistanceToWallLocal(pos) < nearWallThreshold;
        item.name = (IsPractice ? "Practice_" : "Item_") + $"{i:00}" + (item.IsNearWall ? "_wall" : "");
        item.Collected += OnItemCollected;
        activeItems.Add(item);

        // Marks when this item became visible: with one-at-a-time spawning, the time from
        // item_shown to collected is the approach to that specific item.
        if (!IsPractice) logger?.LogEvent("item_shown", item.name);
    }

    /// <summary>Experimenter only (editor key B). Ends the round as not completed.</summary>
    public void AbortRound()
    {
        if (IsRoundActive) EndRound(completed: false);
    }

    void OnItemCollected(Collectable item)
    {
        item.Collected -= OnItemCollected;
        activeItems.Remove(item);
        ItemsCollected++;
        if (!IsPractice) logger?.NotifyCollected(item.name);

        if (spawnOneAtATime && nextItemIndex < currentPositions.Count) SpawnNextItem();
        else if (activeItems.Count == 0) BeginReturnToCenter();
    }

    void BeginReturnToCenter()
    {
        CurrentState = State.ReturningToCenter;
        if (!IsPractice) logger?.LogEvent("all_collected");
        if (pad != null) pad.SetActive(true);
    }

    void EndRound(bool completed)
    {
        if (!IsRoundActive) return;

        ClearItems();
        if (pad != null) pad.SetActive(false);
        SetHudVisible(false);

        if (IsPractice)
        {
            // Practice done: straight to the instructions of round 1 (no questionnaire, nothing recorded).
            logger?.LogEvent(completed ? "practice_end" : "practice_skipped");
            IsPractice = false;
            ShowInstructions();
            return;
        }

        logger?.EndRound(completed);
        ShowQuestionnaire();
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

    void UpdateHud()
    {
        if (hudText == null) return;
        string hud = CurrentState == State.ReturningToCenter
            ? "Return to the centre"
            : $"Items {ItemsCollected}/{ItemsTotal}";
        if (hudText.text != hud) hudText.text = hud;
    }

    void SetHudVisible(bool visible)
    {
        if (hudRoot != null) hudRoot.SetActive(visible);
        else if (hudText != null) hudText.gameObject.SetActive(visible);
    }

    // ------------------------------------------------------------------ environment

    void SetRoomVisible(bool visible)
    {
        playArea.SetVisible(visible);
        if (cam == null) return;
        if (visible)
        {
            cam.clearFlags = originalClearFlags;
            cam.backgroundColor = originalBackground;
        }
        else
        {
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = menuBackground;
        }
    }

    /// <summary>Removes the poke pointers and shrinks the grab sphere, so items must be reached with the hand.</summary>
    void ConfigureHandReach(XROrigin origin)
    {
        if (disablePokeInteractors && origin != null)
            foreach (var poke in origin.GetComponentsInChildren<XRPokeInteractor>(true))
                poke.gameObject.SetActive(false);

        if (handGrabRadius > 0f && handInteractors != null)
            foreach (var interactor in handInteractors)
            {
                if (interactor == null) continue;
                // The near (grab) caster is a sphere; the far caster is a curve, so this only changes grabbing.
                foreach (var caster in interactor.GetComponentsInChildren<SphereInteractionCaster>(true))
                    caster.castRadius = handGrabRadius;
            }
    }

    void SetFarRay(bool on)
    {
        if (handInteractors == null) return;
        foreach (var i in handInteractors)
            if (i != null) i.enableFarCasting = on;
    }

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

    // ------------------------------------------------------------------ layout

    float DistanceToWallLocal(Vector3 p) =>
        Mathf.Min(playArea.width * 0.5f - Mathf.Abs(p.x), playArea.depth * 0.5f - Mathf.Abs(p.z));

    // Heights: low = bend down, mid = chest, high = reach up (still reachable without stretching).
    const float Low = 0.55f, Mid = 1.10f, High = 1.65f;

    /// <summary>
    /// 12 items in the order they appear: 10 near walls (4 corners + 6 along walls, 20-30 cm from the wall,
    /// so participants still choose how close they get) and 2 in the interior. Consecutive items are on
    /// different walls, so every near-wall item is a separate approach, and heights mix low / mid / high.
    /// </summary>
    [ContextMenu("Generate default layout")]
    public void GenerateDefaultLayout()
    {
        if (playArea == null) playArea = FindAnyObjectByType<PlayArea>();
        if (playArea == null) { Debug.LogError("[RoundManager] Assign the PlayArea first."); return; }

        float hw = playArea.width * 0.5f, hd = playArea.depth * 0.5f;
        itemPositions = new List<Vector3>
        {
            new Vector3( 0.20f * hw,  Mid,  hd - 0.25f),        //  0 North wall
            new Vector3(-hw + 0.25f,  Low, -hd + 0.25f),        //  1 South-West corner
            new Vector3( hw - 0.30f,  High, 0.25f * hd),        //  2 East wall
            new Vector3(-0.30f * hw,  1.20f, 0.35f * hd),       //  3 interior
            new Vector3( hw - 0.25f,  Mid, -hd + 0.30f),        //  4 South-East corner
            new Vector3(-hw + 0.25f,  Low,  0.20f * hd),        //  5 West wall
            new Vector3( hw - 0.30f,  High, hd - 0.25f),        //  6 North-East corner
            new Vector3(-0.15f * hw,  Mid, -hd + 0.25f),        //  7 South wall
            new Vector3(-hw + 0.30f,  Low,  hd - 0.30f),        //  8 North-West corner
            new Vector3( 0.35f * hw,  1.00f, -0.30f * hd),      //  9 interior
            new Vector3( hw - 0.25f,  Low, -0.35f * hd),        // 10 East wall
            new Vector3(-hw + 0.30f,  High, -0.30f * hd),       // 11 West wall
        };
    }

    /// <summary>
    /// 4 practice items: easy heights (1.0-1.3 m), around the centre, at least 0.6 m from every wall
    /// (pulled further in automatically for small rooms), alternating sides so people walk between them.
    /// </summary>
    [ContextMenu("Generate default practice layout")]
    public void GenerateDefaultPracticeLayout()
    {
        if (playArea == null) playArea = FindAnyObjectByType<PlayArea>();
        if (playArea == null) { Debug.LogError("[RoundManager] Assign the PlayArea first."); return; }

        // Base positions are ~0.6 m from the centre; shrink them if the room is too small to keep 0.6 m from walls.
        float halfMin = Mathf.Min(playArea.width, playArea.depth) * 0.5f;
        float scale = Mathf.Clamp((halfMin - 0.6f) / 0.6f, 0.55f, 1f);
        practiceItemPositions = new List<Vector3>
        {
            new Vector3( 0.55f * scale, 1.15f,  0.25f * scale),
            new Vector3(-0.50f * scale, 1.25f, -0.25f * scale),
            new Vector3( 0.20f * scale, 1.05f, -0.55f * scale),
            new Vector3(-0.25f * scale, 1.20f,  0.55f * scale),
        };
    }

    void OnDrawGizmosSelected()
    {
        if (playArea == null) return;
        Gizmos.matrix = playArea.transform.localToWorldMatrix;
        for (int i = 0; i < itemPositions.Count; i++)
        {
            var p = itemPositions[i];
            Gizmos.color = DistanceToWallLocal(p) < nearWallThreshold ? Color.red : Color.yellow;
            Gizmos.DrawWireSphere(p, 0.06f);
            Gizmos.DrawLine(p, new Vector3(p.x, 0f, p.z));
#if UNITY_EDITOR
            UnityEditor.Handles.Label(playArea.transform.TransformPoint(p + Vector3.up * 0.1f), i.ToString());
#endif
        }
        Gizmos.color = Color.cyan;
        for (int i = 0; i < practiceItemPositions.Count; i++)
        {
            var p = practiceItemPositions[i];
            Gizmos.DrawWireSphere(p, 0.06f);
            Gizmos.DrawLine(p, new Vector3(p.x, 0f, p.z));
#if UNITY_EDITOR
            UnityEditor.Handles.Label(playArea.transform.TransformPoint(p + Vector3.up * 0.1f), "P" + i);
#endif
        }
        Gizmos.color = Color.green;
        Gizmos.DrawWireSphere(Vector3.zero, padRadius);
    }
}
