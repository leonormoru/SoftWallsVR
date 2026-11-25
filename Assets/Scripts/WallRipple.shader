// Step 5 - ripple shader for the play-area walls (URP).
//
// REAL 3D: the vertex shader moves the wall's vertices along the wall normal, so the
// geometry itself deforms (true depth in stereo, real silhouette, correct occlusion).
// Normals are recomputed from the displacement so the lighting follows the new shape.
//
// Needs the dense mesh from WallMeshGenerator (2.5 cm vertex spacing): a Quad or Plane
// would not have enough vertices to bend smoothly.
//
// Ripple data comes from WallRippleController as global shader values (shared by all walls).
//
// Overview of the file:
//   1. Properties      - values you can tweak per material in the Inspector
//   2. HLSLINCLUDE     - code shared by both passes: variables, wave maths, vertex shader
//   3. ForwardLit pass - draws the wall with colour, grid and lighting
//   4. DepthOnly pass  - writes only depth, with the same deformation

// Name shown in the material's Shader menu (Lab > WallRipple). Unity finds the shader by
// this name, not by the file's folder.
Shader "Lab/WallRipple"
{
    // ==================================================================== 1. PROPERTIES
    // Everything here appears in the material Inspector. Syntax:
    //   _Name ("Label in Inspector", Type) = default value
    // [Header(...)] just adds a bold title above a group of properties.
    // All distances are in metres, because the mesh UVs and world space are in metres.
    Properties
    {
        [Header(Surface)]
        // Same names as URP/Lit (_BaseColor, _BaseMap), so switching an existing Lit
        // material to this shader keeps its colour and texture.
        _BaseColor ("Base colour", Color) = (0.75, 0.8, 0.85, 1)
        _BaseMap ("Texture (optional)", 2D) = "white" {}
        // Grid drawn by the shader itself. Set alpha to 0 to hide it.
        _GridColor ("Grid line colour (alpha = strength)", Color) = (0.1, 0.15, 0.2, 0.8)
        _GridSpacing ("Grid spacing (m)", Float) = 0.25
        _GridLinePx ("Grid line width (pixels)", Range(0.5, 4)) = 1.5
        // Extra light coming from the viewer's position (see the fragment shader).
        _HeadLight ("Light from the viewer", Range(0, 1)) = 0.4
        // Shiny highlight: higher gloss = smaller, sharper highlight.
        _Gloss ("Highlight sharpness", Range(4, 128)) = 32
        _SpecStrength ("Highlight strength", Range(0, 1)) = 0.35
        // Colour added where the wall is displaced (0 m displacement = no glow).
        _RippleTint ("Ripple glow colour", Color) = (0.3, 0.7, 1, 1)
        _TintStrength ("Ripple glow per metre of displacement", Float) = 12

        [Header(Live ripples near the body)]
        // Continuous waves around each body part while it is near a wall.
        _LiveAmplitude ("Wave amplitude (m)", Float) = 0.03   // max height of a wave
        _LiveWavelength ("Wavelength (m)", Float) = 0.15      // distance between two crests
        _LiveSpeed ("Wave speed (m per s)", Float) = 0.35     // how fast the crests move outward
        _LiveRadius ("Reach (m)", Float) = 0.6                // waves fade to 0 at this distance
        _PressDepth ("Dent depth at contact (m)", Float) = 0.05  // how far the wall "gives way"
        _PressRadius ("Dent radius (m)", Float) = 0.15        // size of the dent

        [Header(Impact rings on collision)]
        // A single ring that starts at a collision point and spreads out.
        _ImpactAmplitude ("Amplitude (m)", Float) = 0.05
        _ImpactWavelength ("Wavelength (m)", Float) = 0.2
        _ImpactSpeed ("Speed (m per s)", Float) = 1.0         // how fast the ring grows
        _ImpactWidth ("Ring width (m)", Float) = 0.3          // thickness of the moving ring
        _ImpactLifetime ("Lifetime (s)", Float) = 2.5         // ring is gone after this time
    }

    SubShader
    {
        // Opaque object, drawn with the normal geometry, and only valid in URP.
        // (In the Built-in pipeline this SubShader is skipped and the walls turn magenta.)
        Tags { "RenderType"="Opaque" "Queue"="Geometry" "RenderPipeline"="UniversalPipeline" }

        // ================================================================ 2. SHARED CODE
        // Everything between HLSLINCLUDE and ENDHLSL is copied into every pass below,
        // so both passes deform the wall in exactly the same way.
        HLSLINCLUDE
        // URP core library: transform functions, TEXTURE2D macros, TWO_PI, stereo macros...
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

        // Fixed array sizes (HLSL arrays can't change size at runtime).
        #define MAX_LIVE 3      // must match WallRippleController.MaxLive (head + 2 hands)
        #define MAX_IMPACTS 8   // must match WallRippleController.MaxImpacts

        // Per-material values (the Properties above). Putting them in the UnityPerMaterial
        // buffer makes the shader compatible with URP's SRP Batcher (faster rendering).
        // Every property except textures must be listed here with the same name.
        CBUFFER_START(UnityPerMaterial)
            float4 _BaseMap_ST;   // texture tiling (xy) and offset (zw), filled by Unity
            half4  _BaseColor, _GridColor, _RippleTint;
            float  _GridSpacing, _GridLinePx, _HeadLight, _Gloss, _SpecStrength, _TintStrength;
            float  _LiveAmplitude, _LiveWavelength, _LiveSpeed, _LiveRadius, _PressDepth, _PressRadius;
            float  _ImpactAmplitude, _ImpactWavelength, _ImpactSpeed, _ImpactWidth, _ImpactLifetime;
        CBUFFER_END

        // Texture and its sampler (filtering / wrap settings), declared with URP macros.
        TEXTURE2D(_BaseMap); SAMPLER(sampler_BaseMap);

        // Globals set every frame by WallRippleController with Shader.SetGlobal...
        // They are NOT in Properties / the CBUFFER: one value shared by all walls.
        float4 _RippleLive[MAX_LIVE];       // xyz = closest wall point (world), w = intensity 0..1
        float4 _RippleImpacts[MAX_IMPACTS]; // xyz = hit point (world), w = start time (< 0 = unused)
        float  _RippleTime;                 // current Time.time, same clock as the impact start times
        float  _RippleEnabled;              // 1 = condition C2 (ripples), 0 = C1 (flat walls)

        // ---------------------------------------------------------------- wave maths
        // Each function returns how far (metres) a point on the wall moves along the wall normal.
        // Positive = towards the inside of the room, negative = pushed away from the user.

        // Continuous ripple around a body part that is near the wall, plus a dent where it presses.
        //   p = position of the vertex (world space)
        //   s = one entry of _RippleLive (xyz = centre on the wall, w = intensity)
        float LiveDisplacement(float3 p, float4 s)
        {
            float a = s.w;                       // intensity: 0 = part far away, 1 = touching
            if (a <= 0.001) return 0;            // part not near the wall: nothing to do
            float r = distance(p, s.xyz);        // distance from the vertex to the ripple centre
            if (r > _LiveRadius) return 0;       // vertex outside the reach: skip the maths

            // k = wave number: converts metres to radians, so the wave repeats every _LiveWavelength.
            float k = TWO_PI / _LiveWavelength;

            // Envelope: 1 at the centre, 0 at _LiveRadius. Squaring it makes the fade-out smooth
            // so there is no visible edge where the ripple ends.
            float env = 1 - r / _LiveRadius;
            env *= env;

            // Travelling wave: sin(k * (r - speed * time)).
            // As time grows, each crest is found at a larger r, so the waves move outward.
            float wave = sin(k * (r - _LiveSpeed * _RippleTime)) * _LiveAmplitude * env;

            // Gaussian dent: deepest right under the body part, fading quickly with distance.
            float q = r / _PressRadius;
            float dent = _PressDepth * exp(-q * q);

            // Waves scale with the intensity (a). The dent scales with a * a, so it stays small
            // while the part is approaching and grows mostly at contact. Minus = away from the user.
            return a * wave - a * a * dent;
        }

        // A ring that travels outward from a collision point and fades.
        //   p = position of the vertex (world space)
        //   s = one entry of _RippleImpacts (xyz = hit point, w = time of the hit)
        float ImpactDisplacement(float3 p, float4 s)
        {
            float age = _RippleTime - s.w;       // seconds since the collision
            // Unused slot (w < 0), not started yet, or already finished: no displacement.
            if (s.w < 0 || age < 0 || age > _ImpactLifetime) return 0;

            float r = distance(p, s.xyz);        // distance from the vertex to the hit point
            float front = age * _ImpactSpeed;    // current radius of the ring

            // x = how far this vertex is from the ring, measured in ring widths.
            float x = (r - front) / _ImpactWidth;
            if (abs(x) > 3) return 0;            // more than 3 widths away: practically 0, skip

            // Fade over the lifetime (squared = slow at first, then quicker to 0).
            float fade = 1 - age / _ImpactLifetime;
            float k = TWO_PI / _ImpactWavelength;

            // exp(-x*x) = bell-shaped band around the ring's radius.
            // cos(...)  = small waves inside that band, with a crest exactly on the ring (cos(0) = 1).
            return _ImpactAmplitude * fade * fade * exp(-x * x) * cos(k * (r - front));
        }

        // Total displacement of a point: sum of every live source and every impact ring.
        // [unroll] tells the compiler to copy the loop body N times (faster on mobile GPUs).
        float Displacement(float3 p)
        {
            float d = 0;
            [unroll] for (int i = 0; i < MAX_LIVE; i++)    d += LiveDisplacement(p, _RippleLive[i]);
            [unroll] for (int j = 0; j < MAX_IMPACTS; j++) d += ImpactDisplacement(p, _RippleImpacts[j]);
            return d;
        }

        // ---------------------------------------------------------------- data structures

        // Data read from the mesh for each vertex (filled in by WallMeshGenerator).
        struct Attributes
        {
            float4 positionOS : POSITION;    // position in object (wall) space
            float3 normalOS   : NORMAL;      // -Z: points into the room
            float4 tangentOS  : TANGENT;     // +X: along the wall, horizontally
            float2 uv         : TEXCOORD0;   // in metres (see WallMeshGenerator)
            UNITY_VERTEX_INPUT_INSTANCE_ID   // GPU instancing / stereo: which instance this is
        };

        // Data passed from the vertex shader to the fragment shader.
        // The GPU interpolates these values across each triangle.
        struct Varyings
        {
            float4 positionCS : SV_POSITION; // clip-space position (where it lands on screen)
            float2 uv         : TEXCOORD0;   // UV with the material's tiling/offset applied
            float2 uvMetres   : TEXCOORD1;   // raw UV in metres, for the grid
            float3 positionWS : TEXCOORD2;   // world position after displacement (for lighting)
            float3 normalWS   : TEXCOORD3;   // recomputed normal (for lighting)
            float  disp       : TEXCOORD4;   // displacement in metres (for the glow)
            UNITY_VERTEX_OUTPUT_STEREO       // required for single-pass stereo on Quest
        };

        // ---------------------------------------------------------------- vertex shader
        // Runs once per vertex (and once per eye). This is where the wall really deforms.
        Varyings vert(Attributes v)
        {
            Varyings o = (Varyings)0;              // start with everything at 0
            // Stereo setup: without these two lines the wall would only render in one eye on Quest.
            UNITY_SETUP_INSTANCE_ID(v);
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

            // Work in world space, because the ripple centres from C# are in world space.
            float3 p = TransformObjectToWorld(v.positionOS.xyz);
            float3 n = normalize(TransformObjectToWorldNormal(v.normalOS)); // points into the room
            float3 t = normalize(TransformObjectToWorldDir(v.tangentOS.xyz)); // along the wall
            float3 b = cross(n, t);                                           // up the wall
            // n, t, b are three perpendicular directions: off the wall, along it, and up it.

            float d = 0, dt = 0, db = 0;
            // In condition C1 we skip all the wave maths: flat wall and no GPU cost.
            if (_RippleEnabled > 0.5)
            {
                // Displacement here and 1 cm along each surface direction -> slope -> new normal.
                // dt = how much the displacement changes per metre along the wall (slope in t),
                // db = the same going up the wall (slope in b). This is a finite difference.
                const float eps = 0.01;
                d  = Displacement(p);
                dt = (Displacement(p + t * eps) - d) / eps;
                db = (Displacement(p + b * eps) - d) / eps;
            }

            // New normal of the bent surface. For a height field d(t, b) over a plane with
            // normal n, the normal is n tilted against the slopes: n - dt*t - db*b.
            // Without this the lighting would still be that of a flat wall and the relief would
            // be hard to see.
            o.normalWS   = normalize(n - dt * t - db * b);

            // THE deformation: move the vertex d metres along the wall normal.
            o.positionWS = p + n * d;

            // World -> clip space (handles the camera and each eye's projection).
            o.positionCS = TransformWorldToHClip(o.positionWS);

            o.uv         = TRANSFORM_TEX(v.uv, _BaseMap); // applies the material's tiling/offset
            o.uvMetres   = v.uv;                          // untouched, so the grid is always in metres
            o.disp       = d;
            return o;
        }
        ENDHLSL

        // ================================================================ 3. FORWARD PASS
        // The pass that actually draws the colour of the wall.
        Pass
        {
            Name "ForwardLit"
            Tags { "LightMode"="UniversalForward" }  // URP's main drawing pass
            Cull Back   // don't draw the back of the wall (it's only seen from inside the room)

            HLSLPROGRAM
            #pragma vertex vert                 // use the shared vertex shader above
            #pragma fragment frag               // and this fragment shader
            #pragma multi_compile_instancing    // build the instanced variant (needed for stereo)
            // URP lighting: GetMainLight(), SampleSH(), GetWorldSpaceNormalizeViewDir()...
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Lighting.hlsl"

            // Fragment shader: runs once per pixel and returns its colour.
            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i); // stereo: which eye this pixel is for

                // Interpolation between vertices shortens the normal, so normalise it again.
                float3 n = normalize(i.normalWS);
                // Direction from this pixel towards the camera (eye).
                float3 V = GetWorldSpaceNormalizeViewDir(i.positionWS);

                // Base colour = texture * colour (like URP/Lit).
                half3 albedo = SAMPLE_TEXTURE2D(_BaseMap, sampler_BaseMap, i.uv).rgb * _BaseColor.rgb;

                // Procedural grid in metres: straight lines that bend make the deformation easy to read.
                // g = position in grid cells. frac(g - 0.5) - 0.5 = distance to the nearest line,
                // in cells. Dividing by fwidth(g) (how many cells one pixel covers) converts that to
                // PIXELS, so the lines keep the same thickness on screen near and far, and are
                // anti-aliased (no flicker).
                float2 g = i.uvMetres / _GridSpacing;
                float2 lines = abs(frac(g - 0.5) - 0.5) / max(fwidth(g), 1e-5);
                // 1 on a line, 0 between lines. min(x, y) = nearest of the vertical/horizontal line.
                float gridMask = 1 - saturate(min(lines.x, lines.y) / _GridLinePx);
                albedo = lerp(albedo, _GridColor.rgb, gridMask * _GridColor.a);

                // Scene light + ambient
                // Diffuse (Lambert): brightest where the surface faces the light, dot(n, L).
                // SampleSH = ambient light from the environment / light probes.
                Light mainLight = GetMainLight();
                half3 light = mainLight.color * saturate(dot(n, mainLight.direction)) + SampleSH(n);

                // "Head-lamp" from just above the viewer: the relief stays visible whatever the
                // scene lighting is (a light from straight above barely shades vertical walls).
                // Lh = direction towards a virtual light slightly above the eyes.
                float3 Lh = normalize(V + float3(0, 0.5, 0));
                light += saturate(dot(n, Lh)) * _HeadLight;
                // Blinn-Phong highlight: bright where the normal points halfway between the light
                // and the eye. It moves across the waves as they travel, which sells the 3D shape.
                half spec = pow(saturate(dot(n, normalize(Lh + V))), _Gloss) * _SpecStrength;

                half3 col = albedo * light + spec;
                // Glow proportional to how far the wall is displaced (in or out).
                col += _RippleTint.rgb * saturate(abs(i.disp) * _TintStrength);
                return half4(col, 1);   // alpha 1 = fully opaque
            }
            ENDHLSL
        }

        // ================================================================ 4. DEPTH PASS
        // Same displacement for the depth pre-pass, so depth matches what is drawn.
        // URP may draw the scene's depth first (for effects or to save GPU work). If this pass
        // used a flat wall, the depth and the drawn colour wouldn't match and the waves could
        // get clipped.
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ZWrite On      // write to the depth buffer
            ColorMask R    // colour output is not used (URP's standard setting for this pass)
            Cull Back

            HLSLPROGRAM
            #pragma vertex vert                 // same vertex shader = same deformation
            #pragma fragment fragDepth
            #pragma multi_compile_instancing

            // Only depth matters here: the value returned is ignored.
            half fragDepth(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);
                return 0;
            }
            ENDHLSL
        }
    }
}