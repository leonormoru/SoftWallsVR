using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Builds a flat, finely subdivided grid mesh to use as a wall.
/// The default Unity Quad has only 4 vertices and the Plane only 11x11, so neither can show
/// smooth ripples when we displace vertices in the shader (step 5). This mesh can.
///
/// Mesh layout (local space):
///   - lies in the XY plane at z = 0
///   - centred on x (from -width/2 to +width/2), bottom edge at y = 0, top at y = height
///   - front face points toward -Z (same as Unity's built-in Quad)
///   - UVs are in metres, so a texture tiled (4,4) gives 25 cm cells regardless of wall size
///
/// Hidden extensions (optional):
///   - sideExtension:   extra wall past each end (beyond the corners), x from -(width/2 + ext) to +(width/2 + ext)
///   - bottomExtension: extra wall below the floor, y from -ext
///   These parts sit outside the room (behind the neighbouring wall / under the floor), so they are
///   normally invisible. When a ripple bends the wall near a corner or the floor, they fill the gap
///   that would otherwise show the empty space outside.
///   UV (0,0) stays at the real corner on the floor, so the grid/texture lines up the same as before.
/// </summary>
public static class WallMeshGenerator
{
    public static Mesh Create(float width, float height, float vertexSpacing, string name = "WallGrid",
                              float sideExtension = 0f, float bottomExtension = 0f)
    {
        vertexSpacing = Mathf.Max(0.005f, vertexSpacing);
        sideExtension = Mathf.Max(0f, sideExtension);
        bottomExtension = Mathf.Max(0f, bottomExtension);

        // Full size of the mesh including the hidden parts.
        float meshWidth = width + 2f * sideExtension;
        float meshHeight = height + bottomExtension;
        float xMin = -meshWidth * 0.5f;   // left end, past the corner
        float yMin = -bottomExtension;    // bottom edge, below the floor

        int segX = Mathf.Max(1, Mathf.CeilToInt(meshWidth / vertexSpacing));
        int segY = Mathf.Max(1, Mathf.CeilToInt(meshHeight / vertexSpacing));
        int vx = segX + 1;
        int vy = segY + 1;
        int vertexCount = vx * vy;

        var vertices = new Vector3[vertexCount];
        var normals = new Vector3[vertexCount];
        var tangents = new Vector4[vertexCount];
        var uvs = new Vector2[vertexCount];

        for (int j = 0; j < vy; j++)
        {
            float y = yMin + meshHeight * j / segY;
            for (int i = 0; i < vx; i++)
            {
                float x = xMin + meshWidth * i / segX;
                int idx = j * vx + i;
                vertices[idx] = new Vector3(x, y, 0f);
                normals[idx] = Vector3.back;                 // front face toward -Z
                tangents[idx] = new Vector4(1f, 0f, 0f, -1f); // u along +X, v along +Y
                // Measured from the REAL corner and floor (not the mesh edge), so the hidden
                // parts get negative UVs and the visible grid stays where it was.
                uvs[idx] = new Vector2(x + width * 0.5f, y);
            }
        }

        // Two clockwise triangles per cell, as seen from the front (-Z side).
        var triangles = new int[segX * segY * 6];
        int t = 0;
        for (int j = 0; j < segY; j++)
        {
            for (int i = 0; i < segX; i++)
            {
                int v00 = j * vx + i;
                int v10 = v00 + 1;
                int v01 = v00 + vx;
                int v11 = v01 + 1;

                triangles[t++] = v00; triangles[t++] = v01; triangles[t++] = v10;
                triangles[t++] = v01; triangles[t++] = v11; triangles[t++] = v10;
            }
        }

        var mesh = new Mesh { name = name };
        mesh.indexFormat = vertexCount > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.vertices = vertices;
        mesh.normals = normals;
        mesh.tangents = tangents;
        mesh.uv = uvs;
        mesh.triangles = triangles;
        mesh.RecalculateBounds();

        // The ripple shader will push vertices a few cm along Z; enlarge the bounds
        // so Unity doesn't cull the wall when it's displaced.
        Bounds b = mesh.bounds;
        b.Expand(new Vector3(0f, 0f, 0.3f));
        mesh.bounds = b;

        return mesh;
    }
}