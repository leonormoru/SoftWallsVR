using System.Collections;
using System.Collections.Generic;
using TMPro;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.Interactors;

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
/// no respawn, no recenter. The controllers' far ray is only active in the menus (to press buttons).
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
    [Tooltip("Recenter the room on the participant's head when they press Begin. Off by default: the room should " +
             "stay aligned with the physical lab, so calibrate once with A on the ID screen instead.")]
    public bool recenterOnBegin = false;

    [Header("Practice round (not recorded)")]
    [Tooltip("Run a short practice round before the first condition, with items only in the middle of the room.")]
    public bool includePracticeRound = true;
    [Tooltip("Practice item positions (play-area local, metres). Keep them well away from the walls " +
             "(cyan in the Scene view) so the practice never shows how the wall behaves.")]
    public List<Vector3> practiceItemPositions = new List<Vector3>
    {
        new Vector3( 0.55f, 1.10f,  0.20f),
        new Vector3(-0.50f, 1.35f, -0.25f),
        new Vector3( 0.15f, 0.95f, -0.55f),
        new Vector3(-0.25f, 1.45f,  0.55f),
    };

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
    public int ItemsCollected => ItemsTotal - activeItems.Count;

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

        if (handInteractors == null || handInteractors.Length == 0)
        {
            var origin = FindAnyObjectByType<XROrigin>();
            if (origin != null) handInteractors = origin.GetComponentsInChildren<NearFarInteractor>(true);
        }

        cam = tracker != null && tracker.head != null ? tracker.head.GetComponent<Camera>() : Camera.main;
        if (cam != null) { originalClearFlags = cam.clearFlags; originalBackground = cam.backgroundColor; }

        if (hudRoot == null && hudText != null)
        {
            var hudCanvas = hudText.GetComponentInParent<Canvas>(true);
            hudRoot = hudCanvas != null ? hudCanvas.rootCanvas.gameObject : hudText.gameObject;
        }
        if (hudDrawOnTopOfWalls && hudRoot != null && hudRoot.GetComponent<HudAlwaysOnTop>() == null)
            hudRoot.AddComponent<HudAlwaysOnTop>();

        if (itemPositions.Count == 0) GenerateDefaultLayout();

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
        playArea.allowManualRecenter = true; // experimenter calibrates here (A), before handing over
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
        playArea.allowManualRecenter = false;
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
        var positions = IsPractice ? practiceItemPositions : itemPositions;
        for (int i = 0; i < positions.Count; i++)
        {
            var item = Instantiate(collectablePrefab, playArea.transform);
            item.transform.localPosition = positions[i];
            item.SlotIndex = i;
            item.IsNearWall = DistanceToWallLocal(positions[i]) < nearWallThreshold;
            item.name = (IsPractice ? "Practice_" : "Item_") + $"{i:00}" + (item.IsNearWall ? "_wall" : "");
            item.Collected += OnItemCollected;
            activeItems.Add(item);
        }
        ItemsTotal = activeItems.Count;

        CurrentState = State.Collecting;
        UpdateHud();
        SetHudVisible(true);
        logger?.SetCondition(CurrentCondition);
        if (IsPractice) logger?.LogEvent("practice_start");
        else logger?.StartRound();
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
        if (!IsPractice) logger?.NotifyCollected(item.name);

        if (activeItems.Count == 0) BeginReturnToCenter();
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
        Gizmos.color = Color.cyan;
        foreach (var p in practiceItemPositions)
        {
            Gizmos.DrawWireSphere(p, 0.06f);
            Gizmos.DrawLine(p, new Vector3(p.x, 0f, p.z));
        }
        Gizmos.color = Color.green;
        Gizmos.DrawWireSphere(Vector3.zero, padRadius);
    }
}
