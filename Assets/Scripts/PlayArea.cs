using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Builds the bounded play area (floor + 4 subdivided walls) at runtime and lets you
/// recenter it on the user so it lines up with the physical lab room.
///
/// Also exposes the wall geometry that later steps need:
///   - step 4 (collisions / distance): SignedDistance, DistanceToNearestWall
///   - step 5 (ripples): ClosestPointOnNearestWall
///
/// Coordinate convention (local space of this object):
///   X = width, Z = depth, Y = up, origin = centre of the floor.
/// </summary>
public class PlayArea : MonoBehaviour
{
    [Header("Size (metres) = physical room minus 50 cm on every side")]
    [Min(0.5f)] public float width = 2.5f;        // along local X
    [Min(0.5f)] public float depth = 2.5f;        // along local Z
    [Min(0.5f)] public float wallHeight = 2.5f;

    [Tooltip("Distance between wall vertices. 0.025 = 2.5 cm (about 10k vertices per 2.5 m wall).")]
    [Range(0.01f, 0.1f)] public float vertexSpacing = 0.025f;

    [Header("Materials")]
    public Material wallMaterial;
    public Material floorMaterial;

    [Header("Calibration")]
    [Tooltip("The XR camera (Main Camera under the XR Origin). Falls back to Camera.main.")]
    public Transform head;

    [Tooltip("Recenter: right controller A button by default. In the editor you can also press R.")]
    public InputActionProperty recenterAction =
        new InputActionProperty(new InputAction("Recenter", InputActionType.Button,
                                                "<XRController>{RightHand}/primaryButton"));

    [Tooltip("Remember the last calibration between app launches (headset builds only).")]
    public bool saveCalibration = true;

    [Tooltip("In the editor / XR simulator, centre the room on the camera automatically when Play starts.")]
    public bool recenterOnStartInEditor = true;

    [Tooltip("When false, the recenter button (A / R) does nothing. RoundManager turns it off outside the start menu.")]
    public bool allowManualRecenter = true;

    // ------------------------------------------------------------------ walls

    public class Wall
    {
        public string Name;
        public Transform Transform;
        public MeshRenderer Renderer;
        public float Length;

        /// <summary>World-space normal pointing into the play area.</summary>
        public Vector3 InwardNormal => -Transform.forward;

        /// <summary>Positive = inside the play area, 0 = on the wall, negative = through it.</summary>
        public float SignedDistance(Vector3 worldPos) =>
            Vector3.Dot(worldPos - Transform.position, InwardNormal);

        /// <summary>Projection of a point onto the wall plane (world space).</summary>
        public Vector3 ClosestPoint(Vector3 worldPos) =>
            worldPos - SignedDistance(worldPos) * InwardNormal;
    }

    public IReadOnlyList<Wall> Walls => walls;
    public event System.Action Recentered;

    readonly List<Wall> walls = new List<Wall>();
    readonly List<Mesh> generatedMeshes = new List<Mesh>();

    const string PrefX = "PlayArea.x", PrefZ = "PlayArea.z", PrefYaw = "PlayArea.yaw";

    // ------------------------------------------------------------------ lifecycle

    void Awake()
    {
        head = ResolveHead();
        Build();
        // The editor's simulated camera position is arbitrary, so never reuse a saved calibration there.
        if (saveCalibration && !Application.isEditor) LoadCalibration();
    }

    System.Collections.IEnumerator Start()
    {
        if (!Application.isEditor || !recenterOnStartInEditor) yield break;
        // Wait until the headset (or simulator) actually reports a pose: in the first frames the camera
        // still sits at the rig origin, and recentering there puts the room in the wrong place.
        float waited = 0f;
        while (head != null && head.localPosition.sqrMagnitude < 1e-6f && waited < 5f)
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }
        yield return null;
        Recenter();
    }

    void OnEnable()
    {
        var action = recenterAction.action;
        if (action == null) return;
        action.performed += OnRecenterPressed;
        action.Enable();
    }

    void OnDisable()
    {
        var action = recenterAction.action;
        if (action == null) return;
        action.performed -= OnRecenterPressed;
        if (recenterAction.reference == null) action.Disable(); // only disable our own embedded action
    }

    void Update()
    {
#if UNITY_EDITOR
        if (allowManualRecenter && Keyboard.current != null && Keyboard.current.rKey.wasPressedThisFrame) Recenter();
#endif
    }

    /// <summary>Shows or hides the whole room (floor, walls, lights, anything under it with a Renderer).</summary>
    public void SetVisible(bool visible)
    {
        foreach (var r in GetComponentsInChildren<Renderer>(true)) r.enabled = visible;
        foreach (var l in GetComponentsInChildren<Light>(true)) l.enabled = visible;
    }

    void OnDestroy()
    {
        foreach (var m in generatedMeshes) if (m != null) Destroy(m);
    }

    void OnRecenterPressed(InputAction.CallbackContext _) { if (allowManualRecenter) Recenter(); }

    // ------------------------------------------------------------------ building

    void Build()
    {
        // Floor: Unity's Plane is 10 x 10 m, so scale it down to the play area.
        var floor = GameObject.CreatePrimitive(PrimitiveType.Plane);
        floor.name = "Floor";
        floor.transform.SetParent(transform, false);
        floor.transform.localScale = new Vector3(width / 10f, 1f, depth / 10f);
        if (floorMaterial != null) floor.GetComponent<MeshRenderer>().sharedMaterial = floorMaterial;

        // Each wall mesh faces -Z locally, so the yaw below turns it to face the centre.
        AddWall("North", new Vector3(0f, 0f,  depth * 0.5f),   0f, width);
        AddWall("East",  new Vector3( width * 0.5f, 0f, 0f),  90f, depth);
        AddWall("South", new Vector3(0f, 0f, -depth * 0.5f), 180f, width);
        AddWall("West",  new Vector3(-width * 0.5f, 0f, 0f), 270f, depth);
    }

    void AddWall(string wallName, Vector3 localPos, float yaw, float length)
    {
        var go = new GameObject("Wall_" + wallName);
        go.transform.SetParent(transform, false);
        go.transform.localPosition = localPos;
        go.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);

        var mesh = WallMeshGenerator.Create(length, wallHeight, vertexSpacing, "WallMesh_" + wallName);
        generatedMeshes.Add(mesh);

        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        if (wallMaterial != null) mr.sharedMaterial = wallMaterial;

        walls.Add(new Wall { Name = wallName, Transform = go.transform, Renderer = mr, Length = length });
    }

    // ------------------------------------------------------------------ queries

    /// <summary>Distance from a point to the closest wall (positive inside).</summary>
    public float DistanceToNearestWall(Vector3 worldPos, out Wall nearest)
    {
        nearest = null;
        float best = float.MaxValue;
        foreach (var w in walls)
        {
            float d = w.SignedDistance(worldPos);
            if (d < best) { best = d; nearest = w; }
        }
        return best;
    }

    public float DistanceToNearestWall(Vector3 worldPos) => DistanceToNearestWall(worldPos, out _);

    /// <summary>Point on the nearest wall closest to worldPos (the ripple centre in step 5).</summary>
    public Vector3 ClosestPointOnNearestWall(Vector3 worldPos, out Wall nearest)
    {
        DistanceToNearestWall(worldPos, out nearest);
        return nearest.ClosestPoint(worldPos);
    }

    /// <summary>True if the point is within the floor footprint (ignores height).</summary>
    public bool IsInside(Vector3 worldPos) => DistanceToNearestWall(worldPos) > 0f;

    // ------------------------------------------------------------------ calibration

    /// <summary>
    /// Moves the play area so its centre is under the user's head and its North wall is
    /// in front of them. Procedure: stand in the middle of the physical room, face the
    /// wall you chose as "North", press A.
    /// </summary>
    public void Recenter()
    {
        if (head == null || head.GetComponent<Camera>() == null) head = ResolveHead();
        if (head == null) { Debug.LogWarning("[PlayArea] No head transform to recenter on."); return; }

        Vector3 fwd = Vector3.ProjectOnPlane(head.forward, Vector3.up);
        if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.ProjectOnPlane(head.up, Vector3.up); // looking straight down
        float yaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;

        ApplyCalibration(head.position.x, head.position.z, yaw);
        if (saveCalibration) SaveCalibration();

        Debug.Log($"[PlayArea] Recentered at ({head.position.x:F2}, {head.position.z:F2}), yaw {yaw:F0}°");
        Recentered?.Invoke();
    }

    /// <summary>
    /// The head must be the tracked headset CAMERA (XR Origin > Camera Offset > Main Camera).
    /// Its parent "Camera Offset" never moves with the headset, so using it would always centre the room
    /// on the rig origin instead of on the user. If the field points at anything without a Camera,
    /// the XR Origin's camera is used instead.
    /// </summary>
    Transform ResolveHead()
    {
        if (head != null && head.GetComponent<Camera>() != null) return head;

        var origin = FindAnyObjectByType<XROrigin>();
        Transform cam = origin != null && origin.Camera != null ? origin.Camera.transform
                      : (Camera.main != null ? Camera.main.transform : null);

        if (head != null && cam != null)
            Debug.LogWarning($"[PlayArea] 'Head' was set to '{head.name}', which is not the headset camera. Using '{cam.name}' instead.");
        return cam != null ? cam : head;
    }

    void ApplyCalibration(float x, float z, float yaw)
    {
        // Keep the current height: with the XR Origin on Floor tracking, y = 0 is the real floor.
        transform.SetPositionAndRotation(new Vector3(x, transform.position.y, z),
                                         Quaternion.Euler(0f, yaw, 0f));
    }

    void SaveCalibration()
    {
        PlayerPrefs.SetFloat(PrefX, transform.position.x);
        PlayerPrefs.SetFloat(PrefZ, transform.position.z);
        PlayerPrefs.SetFloat(PrefYaw, transform.eulerAngles.y);
        PlayerPrefs.Save();
    }

    void LoadCalibration()
    {
        if (!PlayerPrefs.HasKey(PrefX)) return;
        ApplyCalibration(PlayerPrefs.GetFloat(PrefX), PlayerPrefs.GetFloat(PrefZ), PlayerPrefs.GetFloat(PrefYaw));
    }

    [ContextMenu("Clear saved calibration")]
    void ClearCalibration()
    {
        PlayerPrefs.DeleteKey(PrefX);
        PlayerPrefs.DeleteKey(PrefZ);
        PlayerPrefs.DeleteKey(PrefYaw);
    }

    // ------------------------------------------------------------------ editor preview

    void OnDrawGizmos()
    {
        Gizmos.matrix = transform.localToWorldMatrix;
        Gizmos.color = new Color(1f, 0.5f, 0f, 0.8f);
        Gizmos.DrawWireCube(new Vector3(0f, wallHeight * 0.5f, 0f), new Vector3(width, wallHeight, depth));
        Gizmos.color = Color.cyan; // arrow toward North
        Gizmos.DrawLine(Vector3.zero, new Vector3(0f, 0f, depth * 0.5f));
    }
}