using System;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;

public enum Condition { C1_Static, C2_Ripple }

/// <summary>
/// Records everything we need for the analysis into CSV files on the device.
///
/// Files (in Application.persistentDataPath/Logs/):
///   {participant}_{date_time}/samples.csv  - head/hand positions + wall distances, sampleRate times per second
///   {participant}_{date_time}/events.csv   - session start, round start/end, collisions, items, questionnaire breaks
///   summary.csv                             - ONE row per round, appended across all participants (ready for analysis)
///
/// Avoidance distance ("closest distance per approach"):
///   An approach starts when a body part comes closer than approachEnterDistance (40 cm) to a wall and
///   ends when it moves back out past approachEnterDistance + approachExitMargin (45 cm). The closest
///   distance reached during each approach is logged as an "approach" event, and summary.csv gets the
///   number of approaches and the MEAN of those closest distances, per body part and for "any" part
///   (= whichever part is closest to a wall at each moment). Negative values = the approach touched the wall.
///
/// Positions are logged in PLAY-AREA coordinates (origin = centre of the floor, +Z = North wall),
/// so data from different sessions/calibrations line up.
///
/// Driven by RoundManager:
///   BeginSession(id, detail)  -> new folder for this participant
///   SetCondition(c); StartRound(); NotifyCollected(name); EndRound(completed)   (once per condition)
///   EndSession()              -> closes the files
/// </summary>
[DefaultExecutionOrder(50)] // after BodyTracker (-50), so we read this frame's values
public class SessionLogger : MonoBehaviour
{
    [Header("References")]
    public BodyTracker tracker;

    [Header("Session (set by RoundManager)")]
    public string participantId = "P00";
    public Condition condition = Condition.C2_Ripple;

    [Header("Sampling")]
    [Range(1f, 90f)] public float sampleRate = 20f;
    [Tooltip("A body part closer than this (metres) counts as 'near the wall' in the summary.")]
    public float nearThreshold = 0.20f;

    [Header("Avoidance distance (per approach)")]
    [Tooltip("An approach starts when a body part comes closer than this to a wall (metres).")]
    public float approachEnterDistance = 0.40f;
    [Tooltip("The approach only ends once the part is this much further away again (stops tracking jitter " +
             "around the threshold from splitting one approach into several).")]
    public float approachExitMargin = 0.05f;

    // ------------------------------------------------------------------ public state

    public bool IsRecording { get; private set; }
    public bool HasSession => samplesWriter != null;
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

        // Approaches, indexed 0 = head, 1 = left hand, 2 = right hand, 3 = any part (closest of the three)
        public int[] Approaches = new int[ApproachTracks];
        public double[] SumApproachMin = new double[ApproachTracks];
        public float MeanApproachMin(int track) =>
            Approaches[track] > 0 ? (float)(SumApproachMin[track] / Approaches[track]) : float.NaN;

        public int TotalCollisions => Collisions[0] + Collisions[1] + Collisions[2];
        public float MeanDistance(int part) =>
            SampleCount[part] > 0 ? (float)(SumDistance[part] / SampleCount[part]) : float.NaN;
        public float OverallMinDistance => Mathf.Min(MinDistance[0], Mathf.Min(MinDistance[1], MinDistance[2]));
    }

    // ------------------------------------------------------------------ private

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture; // always '.' decimals (PT locale uses ',')

    const int ApproachTracks = 4;
    const int AnyTrack = 3;
    static readonly string[] TrackNames = { "Head", "LeftHand", "RightHand", "Any" };

    // state of the approach currently in progress, per track
    readonly bool[] inApproach = new bool[ApproachTracks];
    readonly float[] approachMin = new float[ApproachTracks];
    readonly float[] approachStart = new float[ApproachTracks];
    readonly string[] approachWall = new string[ApproachTracks];

    StreamWriter samplesWriter, eventsWriter;
    float roundStartTime, sampleAccumulator, flushTimer;
    Transform areaTransform;

    // ------------------------------------------------------------------ lifecycle

    void Awake()
    {
        if (tracker == null) tracker = FindAnyObjectByType<BodyTracker>();
    }

    void LateUpdate()
    {
        if (!IsRecording || tracker == null) return;

        float dt = Time.deltaTime;
        bool anyContact = false, anyNear = false;
        float closest = float.PositiveInfinity;
        string closestWall = "";

        foreach (var p in tracker.Points)
        {
            if (!p.IsValid) continue;
            int i = (int)p.Part;
            string wallName = p.Wall != null ? p.Wall.Name : "";
            if (p.IsColliding) anyContact = true;
            if (p.Distance < nearThreshold) anyNear = true;
            if (p.Distance < Current.MinDistance[i]) Current.MinDistance[i] = p.Distance;

            UpdateApproach(i, p.Distance, wallName);
            if (p.Distance < closest) { closest = p.Distance; closestWall = wallName; }
        }
        if (!float.IsInfinity(closest)) UpdateApproach(AnyTrack, closest, closestWall);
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

    /// <summary>Starts a new participant: closes any previous files and opens a new folder.</summary>
    public void BeginSession(string id, string detail = "")
    {
        if (IsRecording) EndRound(completed: false);
        CloseFiles();

        participantId = id;
        RoundIndex = 0;
        Current = null;
        EnsureSessionFiles();
        LogEvent("session_start", detail);
        FlushAll();
        Debug.Log($"[Logger] Session for {id} started. Folder: {SessionFolder}");
    }

    /// <summary>Closes the current participant's files.</summary>
    public void EndSession()
    {
        if (IsRecording) EndRound(completed: false);
        LogEvent("session_end");
        CloseFiles();
    }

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
        for (int i = 0; i < ApproachTracks; i++) inApproach[i] = false;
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
        Debug.Log($"[Logger] Round {RoundIndex} started ({condition}).");
    }

    public void EndRound(bool completed = true)
    {
        if (!IsRecording) return;

        WriteSample();
        for (int i = 0; i < ApproachTracks; i++)      // an approach still open when the round ends still counts
            if (inApproach[i]) CloseApproach(i);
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

    /// <summary>Call from the collectable flow when an item is picked up.</summary>
    public void NotifyCollected(string itemName)
    {
        if (!IsRecording) return;
        Current.ItemsCollected++;
        LogEvent("collected", itemName, Current.ItemsCollected.ToString(Inv));
    }

    /// <summary>Generic event line, e.g. LogEvent("questionnaire_shown").</summary>
    public void LogEvent(string evt, string detail = "", string value = "", string part = "", string wall = "")
    {
        if (eventsWriter == null) return;
        eventsWriter.WriteLine(string.Join(",",
            Esc(participantId), RoundIndex.ToString(Inv), condition.ToString(), F(RoundTime),
            evt, part, wall, value, Esc(detail)));
    }

    public void SetCondition(Condition c)
    {
        if (IsRecording) { Debug.LogWarning("[Logger] Can't change condition during a round."); return; }
        condition = c;
        ConditionChanged?.Invoke(condition);
    }

    // ------------------------------------------------------------------ approaches

    void UpdateApproach(int track, float distance, string wall)
    {
        if (!inApproach[track])
        {
            if (distance < approachEnterDistance)
            {
                inApproach[track] = true;
                approachMin[track] = distance;
                approachWall[track] = wall;
                approachStart[track] = RoundTime;
            }
            return;
        }

        if (distance < approachMin[track])
        {
            approachMin[track] = distance;
            approachWall[track] = wall;
        }
        if (distance > approachEnterDistance + approachExitMargin) CloseApproach(track);
    }

    void CloseApproach(int track)
    {
        inApproach[track] = false;
        Current.Approaches[track]++;
        Current.SumApproachMin[track] += approachMin[track];
        // value = closest distance in this approach; detail = how long the approach lasted (s)
        LogEvent("approach", F(RoundTime - approachStart[track]), F(approachMin[track]),
                 TrackNames[track], approachWall[track]);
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
        "mean_d_head,mean_d_lh,mean_d_rh," +
        "approach_enter_m," +
        "approaches_head,approaches_lh,approaches_rh,approaches_any," +
        "mean_approach_min_head,mean_approach_min_lh,mean_approach_min_rh,mean_approach_min_any";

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

        // If summary.csv was written by an older version (different columns), keep it under another name
        // and start a fresh one, so one file never mixes two column layouts.
        if (!isNew)
        {
            string firstLine;
            using (var r = new StreamReader(path)) firstLine = r.ReadLine();
            if (firstLine != SummaryHeader)
            {
                File.Move(path, Path.Combine(LogsRoot, $"summary_old_{DateTime.Now:yyyyMMdd_HHmmss}.csv"));
                isNew = true;
            }
        }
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
                FOrEmpty(s.MeanDistance(0)), FOrEmpty(s.MeanDistance(1)), FOrEmpty(s.MeanDistance(2)),
                F(approachEnterDistance),
                s.Approaches[0].ToString(Inv), s.Approaches[1].ToString(Inv),
                s.Approaches[2].ToString(Inv), s.Approaches[3].ToString(Inv),
                FOrEmpty(s.MeanApproachMin(0)), FOrEmpty(s.MeanApproachMin(1)),
                FOrEmpty(s.MeanApproachMin(2)), FOrEmpty(s.MeanApproachMin(3))));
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
}
