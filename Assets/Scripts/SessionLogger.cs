using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.InputSystem;

public enum Condition { C1_Static, C2_Ripple }

/// <summary>
/// Records everything we need for the analysis into CSV files on the device.
///
/// Files (in Application.persistentDataPath/Logs/):
///   {participant}_{date_time}/samples.csv  - head/hand positions + wall distances, sampleRate times per second
///   {participant}_{date_time}/events.csv   - round start/end, collision start/end, item collected, custom events
///   summary.csv                             - ONE row per round, appended across all sessions (ready for analysis)
///
/// Positions are logged in PLAY-AREA coordinates (origin = centre of the floor, +Z = North wall),
/// so data from different sessions/calibrations line up.
///
/// Usage from other scripts (round flow / collectables):
///   logger.condition = Condition.C1_Static;   // before starting
///   logger.StartRound();
///   logger.NotifyCollected("Cube_3");
///   logger.EndRound();                        // completed = true
///   logger.RoundEnded += summary => ...       // e.g. show end screen
///
/// Temporary test controls (until the round flow exists):
///   B (right controller) / T key : start or stop a round
///   X (left controller)  / C key : switch condition C1 <-> C2 (only between rounds)
/// </summary>
[DefaultExecutionOrder(50)] // after BodyTracker (-50), so we read this frame's values
public class SessionLogger : MonoBehaviour
{
    [Header("References")]
    public BodyTracker tracker;

    [Header("Session")]
    public string participantId = "P01";
    public Condition condition = Condition.C2_Ripple;

    [Header("Sampling")]
    [Range(1f, 90f)] public float sampleRate = 20f;
    [Tooltip("A body part closer than this (metres) counts as 'near the wall' in the summary.")]
    public float nearThreshold = 0.20f;

    [Header("Temporary test controls")]
    public bool enableTestControls = true;
    public InputActionProperty toggleRoundAction = new InputActionProperty(
        new InputAction("ToggleRound", InputActionType.Button, "<XRController>{RightHand}/secondaryButton"));
    public InputActionProperty toggleConditionAction = new InputActionProperty(
        new InputAction("ToggleCondition", InputActionType.Button, "<XRController>{LeftHand}/primaryButton"));

    // ------------------------------------------------------------------ public state

    public bool IsRecording { get; private set; }
    public int RoundIndex { get; private set; }
    public float RoundTime => IsRecording ? Time.time - roundStartTime : 0f;
    public string SessionFolder { get; private set; }
    public RoundSummary Current { get; private set; }

    public event Action<RoundSummary> RoundEnded;
    public event Action<Condition> ConditionChanged;

    public class RoundSummary
    {
        public string Participant;
        public int Round;
        public Condition Condition;
        public DateTime StartedAt;
        public float Duration;
        public bool Completed;
        public int ItemsCollected;

        // indexed by (int)BodyPart: 0 = head, 1 = left hand, 2 = right hand
        public int[] Collisions = new int[3];
        public float[] MinDistance = { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
        public double[] SumDistance = new double[3];
        public int[] SampleCount = new int[3];

        public float ContactTime;   // seconds with at least one part touching a wall
        public float NearTime;      // seconds with at least one part within nearThreshold

        public int TotalCollisions => Collisions[0] + Collisions[1] + Collisions[2];
        public float MeanDistance(int part) =>
            SampleCount[part] > 0 ? (float)(SumDistance[part] / SampleCount[part]) : float.NaN;
        public float OverallMinDistance => Mathf.Min(MinDistance[0], Mathf.Min(MinDistance[1], MinDistance[2]));
    }

    // ------------------------------------------------------------------ private

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture; // always '.' decimals (PT locale uses ',')

    StreamWriter samplesWriter, eventsWriter;
    float roundStartTime, sampleAccumulator, flushTimer;
    Transform areaTransform;

    // ------------------------------------------------------------------ lifecycle

    void Awake()
    {
        if (tracker == null) tracker = FindAnyObjectByType<BodyTracker>();
    }

    void OnEnable()
    {
        Bind(toggleRoundAction, OnToggleRound);
        Bind(toggleConditionAction, OnToggleCondition);
    }

    void OnDisable()
    {
        Unbind(toggleRoundAction, OnToggleRound);
        Unbind(toggleConditionAction, OnToggleCondition);
    }

    void Update()
    {
#if UNITY_EDITOR
        if (enableTestControls && Keyboard.current != null)
        {
            if (Keyboard.current.tKey.wasPressedThisFrame) ToggleRound();
            if (Keyboard.current.cKey.wasPressedThisFrame) ToggleCondition();
        }
#endif
    }

    void LateUpdate()
    {
        if (!IsRecording || tracker == null) return;

        float dt = Time.deltaTime;
        bool anyContact = false, anyNear = false;

        foreach (var p in tracker.Points)
        {
            if (!p.IsValid) continue;
            int i = (int)p.Part;
            if (p.IsColliding) anyContact = true;
            if (p.Distance < nearThreshold) anyNear = true;
            if (p.Distance < Current.MinDistance[i]) Current.MinDistance[i] = p.Distance;
        }
        if (anyContact) Current.ContactTime += dt;
        if (anyNear) Current.NearTime += dt;

        float interval = 1f / sampleRate;
        sampleAccumulator += dt;
        if (sampleAccumulator >= interval)
        {
            sampleAccumulator = Mathf.Min(sampleAccumulator - interval, interval); // don't burst after a hitch
            WriteSample();
        }

        flushTimer += dt;
        if (flushTimer >= 1f) { flushTimer = 0f; FlushAll(); }
    }

    // Quest pauses the app when the headset is taken off: make sure data is on disk.
    void OnApplicationPause(bool paused) { if (paused) FlushAll(); }

    void OnApplicationQuit() { if (IsRecording) EndRound(completed: false); CloseFiles(); }

    void OnDestroy() { if (IsRecording) EndRound(completed: false); CloseFiles(); }

    // ------------------------------------------------------------------ public API

    public void StartRound()
    {
        if (IsRecording) { Debug.LogWarning("[Logger] Round already running."); return; }
        if (tracker == null || tracker.playArea == null) { Debug.LogError("[Logger] No BodyTracker / PlayArea."); return; }

        areaTransform = tracker.playArea.transform;
        EnsureSessionFiles();

        RoundIndex++;
        IsRecording = true;
        roundStartTime = Time.time;
        sampleAccumulator = 0f;
        Current = new RoundSummary
        {
            Participant = participantId,
            Round = RoundIndex,
            Condition = condition,
            StartedAt = DateTime.Now
        };

        tracker.CollisionStarted += OnCollisionStarted;
        tracker.CollisionEnded += OnCollisionEnded;

        LogEvent("round_start");
        WriteSample();
        Debug.Log($"[Logger] Round {RoundIndex} started ({condition}). Folder: {SessionFolder}");
    }

    public void EndRound(bool completed = true)
    {
        if (!IsRecording) return;

        WriteSample();
        Current.Duration = RoundTime;
        Current.Completed = completed;
        LogEvent("round_end", completed ? "completed" : "aborted", F(Current.Duration));

        tracker.CollisionStarted -= OnCollisionStarted;
        tracker.CollisionEnded -= OnCollisionEnded;
        IsRecording = false;

        AppendSummary(Current);
        FlushAll();

        Debug.Log($"[Logger] Round {Current.Round} ended: {Current.Duration:F1}s, " +
                  $"{Current.TotalCollisions} collisions, min distance {Current.OverallMinDistance:F3} m");
        RoundEnded?.Invoke(Current);
    }

    /// <summary>Call from the collectable script when an item is picked up.</summary>
    public void NotifyCollected(string itemName)
    {
        if (!IsRecording) return;
        Current.ItemsCollected++;
        LogEvent("collected", itemName, Current.ItemsCollected.ToString(Inv));
    }

    /// <summary>Generic event line, e.g. LogEvent("questionnaire", "safety", "6").</summary>
    public void LogEvent(string evt, string detail = "", string value = "", string part = "", string wall = "")
    {
        if (eventsWriter == null) return;
        eventsWriter.WriteLine(string.Join(",",
            Esc(participantId), RoundIndex.ToString(Inv), condition.ToString(), F(RoundTime),
            evt, part, wall, value, Esc(detail)));
    }

    public void ToggleRound()
    {
        if (IsRecording) EndRound(completed: false);
        else StartRound();
    }

    public void ToggleCondition()
    {
        if (IsRecording) { Debug.LogWarning("[Logger] Can't change condition during a round."); return; }
        SetCondition(condition == Condition.C1_Static ? Condition.C2_Ripple : Condition.C1_Static);
    }

    public void SetCondition(Condition c)
    {
        condition = c;
        Debug.Log($"[Logger] Condition = {condition}");
        ConditionChanged?.Invoke(condition);
    }

    // ------------------------------------------------------------------ collision callbacks

    void OnCollisionStarted(BodyTracker.Point p)
    {
        Current.Collisions[(int)p.Part]++;
        LogEvent("collision_start", "", F(p.Distance), p.Part.ToString(), p.Wall != null ? p.Wall.Name : "");
    }

    void OnCollisionEnded(BodyTracker.Point p, float duration)
    {
        LogEvent("collision_end", "", F(duration), p.Part.ToString(), p.Wall != null ? p.Wall.Name : "");
    }

    // ------------------------------------------------------------------ writing

    const string SamplesHeader =
        "participant,round,condition,t," +
        "head_x,head_y,head_z,head_yaw," +
        "lh_x,lh_y,lh_z,rh_x,rh_y,rh_z," +
        "d_head,d_lh,d_rh,d_min," +
        "wall_head,wall_lh,wall_rh," +
        "col_head,col_lh,col_rh";

    const string EventsHeader = "participant,round,condition,t,event,part,wall,value,detail";

    const string SummaryHeader =
        "participant,round,condition,started_at,duration_s,completed,items_collected," +
        "collisions_total,collisions_head,collisions_lh,collisions_rh," +
        "contact_time_s,near_time_s,near_threshold_m," +
        "min_d_head,min_d_lh,min_d_rh,min_d_overall," +
        "mean_d_head,mean_d_lh,mean_d_rh";

    void WriteSample()
    {
        if (samplesWriter == null) return;

        var sb = new StringBuilder(256);
        sb.Append(Esc(participantId)).Append(',')
          .Append(RoundIndex.ToString(Inv)).Append(',')
          .Append(condition).Append(',')
          .Append(F(RoundTime));

        var head = tracker.Get(BodyPart.Head);
        var lh = tracker.Get(BodyPart.LeftHand);
        var rh = tracker.Get(BodyPart.RightHand);

        // positions (play-area local)
        AppendPos(sb, head);
        sb.Append(',').Append(head.IsValid ? F(LocalYaw(head.Transform)) : "");
        AppendPos(sb, lh);
        AppendPos(sb, rh);

        // distances
        float dMin = float.PositiveInfinity;
        foreach (var p in new[] { head, lh, rh })
        {
            sb.Append(',');
            if (!p.IsValid) continue;
            sb.Append(F(p.Distance));
            dMin = Mathf.Min(dMin, p.Distance);
            int i = (int)p.Part;
            Current.SumDistance[i] += p.Distance;
            Current.SampleCount[i]++;
        }
        sb.Append(',').Append(float.IsInfinity(dMin) ? "" : F(dMin));

        // nearest walls
        foreach (var p in new[] { head, lh, rh })
            sb.Append(',').Append(p.IsValid && p.Wall != null ? p.Wall.Name : "");

        // colliding flags
        foreach (var p in new[] { head, lh, rh })
            sb.Append(',').Append(p.IsValid && p.IsColliding ? "1" : "0");

        samplesWriter.WriteLine(sb.ToString());
    }

    void AppendPos(StringBuilder sb, BodyTracker.Point p)
    {
        if (!p.IsValid) { sb.Append(",,,"); return; }
        Vector3 local = areaTransform.InverseTransformPoint(p.Transform.position);
        sb.Append(',').Append(F(local.x)).Append(',').Append(F(local.y)).Append(',').Append(F(local.z));
    }

    float LocalYaw(Transform t)
    {
        Vector3 f = areaTransform.InverseTransformDirection(t.forward);
        return Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg; // 0 = facing North wall
    }

    void AppendSummary(RoundSummary s)
    {
        string path = Path.Combine(LogsRoot, "summary.csv");
        bool isNew = !File.Exists(path);
        using (var w = new StreamWriter(path, append: true, Encoding.UTF8))
        {
            if (isNew) w.WriteLine(SummaryHeader);
            w.WriteLine(string.Join(",",
                Esc(s.Participant), s.Round.ToString(Inv), s.Condition.ToString(),
                s.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", Inv),
                F(s.Duration), s.Completed ? "1" : "0", s.ItemsCollected.ToString(Inv),
                s.TotalCollisions.ToString(Inv),
                s.Collisions[0].ToString(Inv), s.Collisions[1].ToString(Inv), s.Collisions[2].ToString(Inv),
                F(s.ContactTime), F(s.NearTime), F(nearThreshold),
                FOrEmpty(s.MinDistance[0]), FOrEmpty(s.MinDistance[1]), FOrEmpty(s.MinDistance[2]),
                FOrEmpty(s.OverallMinDistance),
                FOrEmpty(s.MeanDistance(0)), FOrEmpty(s.MeanDistance(1)), FOrEmpty(s.MeanDistance(2))));
        }
    }

    // ------------------------------------------------------------------ files

    static string LogsRoot
    {
        get
        {
            string root = Path.Combine(Application.persistentDataPath, "Logs");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    void EnsureSessionFiles()
    {
        if (samplesWriter != null) return; // one session = one folder, many rounds

        string safeId = string.Join("_", participantId.Split(Path.GetInvalidFileNameChars()));
        SessionFolder = Path.Combine(LogsRoot, $"{safeId}_{DateTime.Now:yyyyMMdd_HHmmss}");
        Directory.CreateDirectory(SessionFolder);

        samplesWriter = new StreamWriter(Path.Combine(SessionFolder, "samples.csv"), false, Encoding.UTF8);
        eventsWriter = new StreamWriter(Path.Combine(SessionFolder, "events.csv"), false, Encoding.UTF8);
        samplesWriter.WriteLine(SamplesHeader);
        eventsWriter.WriteLine(EventsHeader);
    }

    void FlushAll()
    {
        samplesWriter?.Flush();
        eventsWriter?.Flush();
    }

    void CloseFiles()
    {
        samplesWriter?.Dispose(); samplesWriter = null;
        eventsWriter?.Dispose(); eventsWriter = null;
    }

    // ------------------------------------------------------------------ helpers

    static string F(float v) => v.ToString("F4", Inv);
    static string FOrEmpty(float v) => float.IsInfinity(v) || float.IsNaN(v) ? "" : F(v);
    static string Esc(string s) =>
        string.IsNullOrEmpty(s) ? "" : (s.IndexOfAny(new[] { ',', '"', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s);

    void OnToggleRound(InputAction.CallbackContext _) { if (enableTestControls) ToggleRound(); }
    void OnToggleCondition(InputAction.CallbackContext _) { if (enableTestControls) ToggleCondition(); }

    static void Bind(InputActionProperty prop, Action<InputAction.CallbackContext> handler)
    {
        var a = prop.action;
        if (a == null) return;
        a.performed += handler;
        a.Enable();
    }

    void Unbind(InputActionProperty prop, Action<InputAction.CallbackContext> handler)
    {
        var a = prop.action;
        if (a == null) return;
        a.performed -= handler;
        if (prop.reference == null) a.Disable();
    }
}
