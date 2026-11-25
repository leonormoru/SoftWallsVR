using System;
using System.Collections.Generic;
using UnityEngine;

public enum BodyPart { Head, LeftHand, RightHand }

/// <summary>
/// SHARED DATA SOURCE for the whole team.
/// Every frame it computes, for the head and both hands:
///   - distance to the nearest wall surface (positive = safe side, <= 0 = touching/through)
///   - the closest point on that wall (ripple centre for the shader)
///   - collision start / end events (for logging and the collision counter)
///
/// Shader script  -> reads Points[i].Distance and Points[i].WallPoint
/// Logger script  -> reads Points every sample, subscribes to CollisionStarted / CollisionEnded
/// Task / UI      -> reads CollisionCount
/// </summary>
[DefaultExecutionOrder(-50)] // runs before scripts that read it in the same frame
public class BodyTracker : MonoBehaviour
{
    [Header("References")]
    public PlayArea playArea;
    [Tooltip("Main Camera under XR Origin > Camera Offset")]
    public Transform head;
    [Tooltip("Left Controller under XR Origin > Camera Offset")]
    public Transform leftHand;
    [Tooltip("Right Controller under XR Origin > Camera Offset")]
    public Transform rightHand;

    [Header("Body sizes (metres)")]
    [Tooltip("Treat the head as a sphere of this radius, so a 'touch' happens before the eyes reach the wall.")]
    public float headRadius = 0.12f;
    [Tooltip("Radius around the controller's tracked point.")]
    public float handRadius = 0.05f;

    [Tooltip("A collision only ends after moving this far back out, so jitter at the surface doesn't count twice.")]
    public float exitHysteresis = 0.02f;

    [Header("Debug")]
    public bool logCollisionsToConsole = true;

    public class Point
    {
        public BodyPart Part;
        public Transform Transform;
        public float Radius;

        // Updated every frame:
        public float Distance;          // surface-to-wall distance in metres (<= 0 means touching)
        public Vector3 WallPoint;       // closest point on the nearest wall, world space
        public PlayArea.Wall Wall;      // which wall is nearest
        public bool IsColliding;
        public float CollisionStartTime;

        public bool IsValid => Transform != null && Transform.gameObject.activeInHierarchy;
    }

    public IReadOnlyList<Point> Points => points;
    public int CollisionCount { get; private set; }

    /// <summary>Fired when a body part starts touching a wall.</summary>
    public event Action<Point> CollisionStarted;
    /// <summary>Fired when it leaves the wall. Second argument = duration in seconds.</summary>
    public event Action<Point, float> CollisionEnded;

    readonly List<Point> points = new List<Point>();

    void Awake()
    {
        if (playArea == null) playArea = FindAnyObjectByType<PlayArea>();
        if (head == null && Camera.main != null) head = Camera.main.transform;

        points.Add(new Point { Part = BodyPart.Head,      Transform = head,      Radius = headRadius });
        points.Add(new Point { Part = BodyPart.LeftHand,  Transform = leftHand,  Radius = handRadius });
        points.Add(new Point { Part = BodyPart.RightHand, Transform = rightHand, Radius = handRadius });
    }

    void LateUpdate()
    {
        if (playArea == null || playArea.Walls.Count == 0) return;

        foreach (var p in points)
        {
            if (!p.IsValid) continue;

            Vector3 pos = p.Transform.position;
            float centreDist = playArea.DistanceToNearestWall(pos, out var wall);
            p.Wall = wall;
            p.WallPoint = wall.ClosestPoint(pos);
            p.Distance = centreDist - p.Radius;

            if (!p.IsColliding && p.Distance <= 0f)
            {
                p.IsColliding = true;
                p.CollisionStartTime = Time.time;
                CollisionCount++;
                if (logCollisionsToConsole) Debug.Log($"[BodyTracker] COLLISION #{CollisionCount}: {p.Part} hit {wall.Name}");
                CollisionStarted?.Invoke(p);
            }
            else if (p.IsColliding && p.Distance > exitHysteresis)
            {
                p.IsColliding = false;
                float duration = Time.time - p.CollisionStartTime;
                if (logCollisionsToConsole) Debug.Log($"[BodyTracker] {p.Part} left {wall.Name} after {duration:F2}s");
                CollisionEnded?.Invoke(p, duration);
            }
        }
    }

    /// <summary>Smallest distance of any tracked part right now (handy for UI / summary).</summary>
    public float MinDistance
    {
        get
        {
            float min = float.MaxValue;
            foreach (var p in points) if (p.IsValid) min = Mathf.Min(min, p.Distance);
            return min;
        }
    }

    public Point Get(BodyPart part) => points[(int)part];

    /// <summary>Call at the start of each round.</summary>
    public void ResetCount()
    {
        CollisionCount = 0;
        foreach (var p in points) p.IsColliding = false;
    }

    // Scene view: line from each part to its wall point, green = far, red = touching.
    void OnDrawGizmos()
    {
        if (!Application.isPlaying) return;
        foreach (var p in points)
        {
            if (!p.IsValid || p.Wall == null) continue;
            Gizmos.color = Color.Lerp(Color.red, Color.green, Mathf.Clamp01(p.Distance / 0.5f));
            Gizmos.DrawLine(p.Transform.position, p.WallPoint);
            Gizmos.DrawWireSphere(p.Transform.position, p.Radius);
        }
    }
}
