using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

/// <summary>
/// Makes every UI element under this object (texts, panels, images) draw on top of the 3D scene,
/// so a head-locked HUD stays visible even when the user is closer to a wall than the HUD's distance.
///
/// How: UI and TextMeshPro shaders take their depth test from "unity_GUIZTestMode". Setting it to
/// Always on this HUD's own material copies (and drawing them last) makes them ignore the walls' depth.
/// Only this object's children are affected; the menu and other UI are untouched.
///
/// RoundManager adds this automatically to the HUD canvas (see "Hud Draw On Top Of Walls").
/// </summary>
public class HudAlwaysOnTop : MonoBehaviour
{
    static readonly int ZTestId = Shader.PropertyToID("unity_GUIZTestMode");
    const int OverlayQueue = 4000; // after all opaque and transparent scene geometry

    bool applied;

    void OnEnable()
    {
        if (!applied) Apply();
    }

    public void Apply()
    {
        foreach (var g in GetComponentsInChildren<Graphic>(true))
        {
            if (g is TMP_Text text)
            {
                // fontMaterial = this text's own instance (keeps the outline/underlay settings).
                var m = text.fontMaterial;
                MakeOverlay(m);
            }
            else
            {
                var m = new Material(g.material) { name = g.material.name + " (HUD on top)" };
                MakeOverlay(m);
                g.material = m;
            }
        }
        applied = true;
    }

    static void MakeOverlay(Material m)
    {
        if (m == null) return;
        m.SetInt(ZTestId, (int)CompareFunction.Always);
        m.renderQueue = OverlayQueue;
    }
}
