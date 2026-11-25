using UnityEngine;

/// <summary>
/// Feeds the Lab/WallRipple shader (step 5). Reads BodyTracker every frame and publishes,
/// as GLOBAL shader values shared by all four walls:
///   _RippleLive[3]     - one continuous source per body part: xyz = closest wall point, w = intensity 0..1
///   _RippleImpacts[8]  - expanding rings started on each collision: xyz = hit point, w = start time
///   _RippleTime        - clock for the waves (Time.time)
///   _RippleEnabled     - 0 in condition C1 (static walls), 1 in C2 (ripple)
///    
/// The ripples are real vertex displacement (the wall geometry moves). Collision detection in
/// BodyTracker still uses the flat wall plane, so the visuals never change the measurements.
///
/// Setup: create a material with the Lab/WallRipple shader, assign it to PlayArea.wallMaterial,
/// and add this component anywhere in the scene.
/// </summary>
// Execution order 0 = after BodyTracker (-50), so we read this frame's distances, and before
// SessionLogger (+50). Rendering always happens after every LateUpdate, so the shader gets
// the values we publish here in the same frame.
[DefaultExecutionOrder(0)]
public class WallRippleController : MonoBehaviour
{
    // ------------------------------------------------------------------ inspector fields

    [Header("References")]
    // Source of the body-part positions, distances and collision events.
    // Left empty in the Inspector -> found automatically in Awake.
    public BodyTracker tracker;
    [Tooltip("Found automatically. Ripples then follow the experiment condition (off in C1, on in C2).")]
    // Used only to know the current condition (C1 / C2) and to hear when it changes.
    public SessionLogger logger;

    [Header("Live ripples")]
    [Tooltip("A body part starts moving the wall when its surface is closer than this (metres).")]
    // Intensity goes linearly from 0 at this distance to 1 when touching the wall.
    public float startDistance = 0.4f;
    // Per-part multipliers, e.g. set handStrength to 0 to make only the head move the wall.
    [Range(0f, 1f)] public float headStrength = 1f;
    [Range(0f, 1f)] public float handStrength = 1f;
    [Tooltip("How fast the intensity follows the body (higher = snappier, lower = smoother).")]
    public float responsiveness = 12f;

    [Header("Impact rings")]
    // If false, collisions don't start expanding rings (the live ripples still work).
    public bool impactRings = true;

    [Header("State")]
    // Master switch sent to the shader. Overwritten automatically by the experiment condition.
    public bool ripplesEnabled = true;

    // ------------------------------------------------------------------ private data

    // Array sizes. These MUST match MAX_LIVE and MAX_IMPACTS in WallRipple.shader:
    // the shader declares fixed-size arrays and reads exactly that many entries.
    const int MaxLive = 3, MaxImpacts = 8;

    // Shader.PropertyToID turns the property name into an int once, so we don't do a
    // string lookup every frame. The names must match the global variables in the shader.
    static readonly int LiveId = Shader.PropertyToID("_RippleLive");
    static readonly int ImpactsId = Shader.PropertyToID("_RippleImpacts");
    static readonly int TimeId = Shader.PropertyToID("_RippleTime");
    static readonly int EnabledId = Shader.PropertyToID("_RippleEnabled");

    // One entry per body part, indexed by (int)BodyPart: 0 = head, 1 = left hand, 2 = right hand.
    // xyz = point on the wall closest to that part (world space), w = ripple intensity 0..1.
    readonly Vector4[] live = new Vector4[MaxLive];

    // Impact rings, used as a ring buffer (see AddImpact / OnCollision).
    // xyz = point of impact (world space), w = Time.time when it happened (-1 = slot unused).
    readonly Vector4[] impacts = new Vector4[MaxImpacts];

    // Index of the slot the next impact will be written to.
    int nextImpact;

    // ------------------------------------------------------------------ lifecycle

    void Awake()
    {
        // Auto-find the other scripts if they weren't assigned in the Inspector.
        if (tracker == null) tracker = FindAnyObjectByType<BodyTracker>();
        if (logger == null) logger = FindAnyObjectByType<SessionLogger>();

        // Mark every impact slot as unused (w = -1), otherwise the shader would treat the
        // zero-filled slots as impacts that happened at time 0 at the world origin.
        ClearImpacts();

        // Unity fixes the size of a global shader array the FIRST time it is set and can't grow it
        // later, so send the full-size arrays right away.
        Publish();
    }

    void OnEnable()
    {
        // Subscribe to collision events: each new collision starts an impact ring.
        if (tracker != null) tracker.CollisionStarted += OnCollision;

        if (logger != null)
        {
            // Follow condition changes (C key / X button, or the round-flow script).
            logger.ConditionChanged += OnConditionChanged;
            // Apply the current condition now, since the event only fires on a change.
            OnConditionChanged(logger.condition);
        }
    }

    void OnDisable()
    {
        // Always unsubscribe what we subscribed in OnEnable, so a disabled or destroyed
        // component is never called by the events.
        if (tracker != null) tracker.CollisionStarted -= OnCollision;
        if (logger != null) logger.ConditionChanged -= OnConditionChanged;

        // Globals stay set after this script stops, so explicitly switch the effect off,
        // otherwise the walls would stay frozen in their last deformed shape.
        Shader.SetGlobalFloat(EnabledId, 0f);
    }

    // ------------------------------------------------------------------ per frame

    void LateUpdate()
    {
        if (tracker != null)
        {
            // Smoothing factor for this frame. Using 1 - exp(-speed * dt) instead of a fixed value
            // makes the smoothing behave the same at 72, 90 or 120 fps. It prevents sudden jumps,
            // e.g. at corners where the nearest wall switches, or when a controller loses tracking.
            float k = 1f - Mathf.Exp(-responsiveness * Time.deltaTime);

            foreach (var p in tracker.Points)
            {
                int i = (int)p.Part;      // array slot for this body part
                float target = 0f;        // intensity we want to reach (0 if the part isn't tracked)

                if (p.IsValid && p.Wall != null)
                {
                    float strength = p.Part == BodyPart.Head ? headStrength : handStrength;

                    // Distance -> intensity:
                    //   Distance >= startDistance  -> 0 (too far, no ripple)
                    //   Distance  = 0 (touching)   -> 1
                    //   Distance  < 0 (through)    -> still 1 (clamped)
                    target = Mathf.Clamp01(1f - p.Distance / startDistance) * strength;

                    // Ripple centre = closest point on the nearest wall (computed by BodyTracker).
                    Vector3 w = p.WallPoint;
                    live[i].x = w.x; live[i].y = w.y; live[i].z = w.z;
                }
                // When the part is invalid we keep its last position and only fade the intensity
                // to 0, so the ripple dies out smoothly where it was instead of jumping elsewhere.

                // Move the current intensity part of the way towards the target.
                live[i].w = Mathf.Lerp(live[i].w, target, k);
            }
        }

        // Send everything to the GPU for this frame.
        Publish();
    }

    // Uploads all ripple data as GLOBAL shader values. Global means every material using the
    // Lab/WallRipple shader (all four walls) sees the same data, so we don't need references to
    // the walls or their materials.
    void Publish()
    {
        Shader.SetGlobalVectorArray(LiveId, live);
        Shader.SetGlobalVectorArray(ImpactsId, impacts);
        // Our own clock, so the impact start times (stored with Time.time) and the shader's
        // "now" come from the same source. Unity's built-in _Time uses a different clock.
        Shader.SetGlobalFloat(TimeId, Time.time);
        // 1 = deform the walls, 0 = flat walls (the shader skips all the wave maths).
        Shader.SetGlobalFloat(EnabledId, ripplesEnabled ? 1f : 0f);
    }

    // ------------------------------------------------------------------ event handlers

    // Called by BodyTracker when a body part starts touching a wall.
    // BodyTracker fires this inside its LateUpdate (-50), so the ring appears this same frame.
    void OnCollision(BodyTracker.Point p)
    {
        // No rings if they're turned off, or in condition C1 (static walls).
        if (!impactRings || !ripplesEnabled) return;

        // Store the impact point and the time it happened. The shader works out the ring's
        // current radius from (current time - start time) * speed.
        Vector3 w = p.WallPoint;
        impacts[nextImpact] = new Vector4(w.x, w.y, w.z, Time.time);

        // Ring buffer: advance to the next slot and wrap back to 0 after the last one.
        // With 8 slots, a 9th collision replaces the oldest ring (which has usually faded already).
        nextImpact = (nextImpact + 1) % MaxImpacts;
    }

    // Called by SessionLogger when the experiment condition changes.
    void OnConditionChanged(Condition c)
    {
        // Ripples only in condition C2. In C1 the walls look the same but never move.
        ripplesEnabled = c == Condition.C2_Ripple;

        // When switching to C1, remove any rings still expanding so they can't show up later.
        if (!ripplesEnabled) ClearImpacts();
    }

    // ------------------------------------------------------------------ helpers

    // Marks every impact slot as unused. The shader ignores entries with a negative start time.
    void ClearImpacts()
    {
        for (int i = 0; i < MaxImpacts; i++) impacts[i] = new Vector4(0f, 0f, 0f, -1f);
        nextImpact = 0;
    }
}