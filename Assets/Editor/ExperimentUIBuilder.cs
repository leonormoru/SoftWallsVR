#if UNITY_EDITOR
using System.Collections.Generic;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit.UI;

/// <summary>
/// Tools > Soft Walls > Build Experiment UI
///
/// Builds the contents of the menu screens used by RoundManager and wires every RoundManager field:
///   Menu Canvas (world space, 1000 x 800, scale 0.001, Tracked Device Graphic Raycaster)
///     Id Panel            title, ID display, 3x4 keypad (NumericKeypad), error text, Start button
///     Instructions Panel  instructions text (filled at runtime), Begin button
///     Questionnaire Panel questionnaire text (filled at runtime), Continue button
/// Also creates Assets/Prefabs/UI/KeypadKey.prefab if it doesn't exist.
///
/// Reuses existing objects with these names; anything INSIDE the three panels is replaced.
/// Everything is one undo step (Ctrl+Z).
/// </summary>
public static class ExperimentUIBuilder
{
    const string KeyPrefabPath = "Assets/Prefabs/UI/KeypadKey.prefab";
    const string CollectablePrefabPath = "Assets/Prefabs/Collectable Object.prefab";
    const string PadMaterialPath = "Assets/Materials/M_Pad.mat";
    const int UILayer = 5;

    static readonly Color PanelColor  = new Color(0.07f, 0.07f, 0.09f, 0.94f);
    static readonly Color ButtonColor = new Color(0.20f, 0.45f, 0.85f, 1f);
    static readonly Color KeyColor    = new Color(0.24f, 0.24f, 0.29f, 1f);
    static readonly Color BoxColor    = new Color(0.14f, 0.14f, 0.17f, 1f);
    static readonly Color ErrorColor  = new Color(1f, 0.45f, 0.45f, 1f);

    [MenuItem("Tools/Soft Walls/Build Experiment UI")]
    public static void Build()
    {
        var rm = Object.FindAnyObjectByType<RoundManager>(FindObjectsInactive.Include);
        if (rm == null)
        {
            EditorUtility.DisplayDialog("Build Experiment UI", "No RoundManager found in the open scene.", "OK");
            return;
        }
        if (!EditorUtility.DisplayDialog("Build Experiment UI",
                "This builds the menu screens on 'Menu Canvas' and fills in the RoundManager fields.\n\n" +
                "Anything currently inside 'Id Panel', 'Instructions Panel' and 'Questionnaire Panel' is replaced.\n\n" +
                "You can undo everything with Ctrl+Z.", "Build", "Cancel"))
            return;

        Undo.IncrementCurrentGroup();
        int undoGroup = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName("Build Experiment UI");

        var notes = new List<string>();

        Canvas canvas = SetupCanvas(notes);
        Button keyPrefab = GetOrCreateKeyPrefab(notes);

        // ---------------------------------------------------------- ID panel
        RectTransform idPanel = ResetPanel(canvas.transform, "Id Panel");

        var title = Text(idPanel, "Title", "Enter your participant number", 44, FontStyles.Bold);
        Top(title.rectTransform, 40, 900, 70);

        var box = CreateUI("Display Box", idPanel);
        Top(box, 120, 420, 90);
        AddImage(box.gameObject, BoxColor);
        var display = Text(box, "Display", "_ _ _", 64, FontStyles.Bold);
        Stretch(display.rectTransform, 0, 0, 0, 0);

        var keys = CreateUI("Keys", idPanel);
        Top(keys, 225, 414, 370);
        var grid = Undo.AddComponent<GridLayoutGroup>(keys.gameObject);
        grid.cellSize = new Vector2(130, 85);
        grid.spacing = new Vector2(12, 10);
        grid.constraint = GridLayoutGroup.Constraint.FixedColumnCount;
        grid.constraintCount = 3;
        grid.childAlignment = TextAnchor.UpperCenter;

        var error = Text(idPanel, "Error Text", "", 30, FontStyles.Normal);
        error.color = ErrorColor;
        Top(error.rectTransform, 605, 900, 45);

        var startButton = CreateButton(idPanel, "Start Button", "Start", ButtonColor, 40);
        Top((RectTransform)startButton.transform, 665, 300, 90);

        var keypad = idPanel.GetComponent<NumericKeypad>();
        if (keypad == null) keypad = Undo.AddComponent<NumericKeypad>(idPanel.gameObject);
        Undo.RecordObject(keypad, "Configure keypad");
        keypad.keyPrefab = keyPrefab;
        keypad.keyContainer = keys;
        keypad.display = display;
        keypad.placeholder = "_ _ _";
        EditorUtility.SetDirty(keypad);

        // ---------------------------------------------------------- Instructions panel
        RectTransform instrPanel = ResetPanel(canvas.transform, "Instructions Panel");
        var instrText = Text(instrPanel, "Instructions Text", "(instructions are filled in at runtime)", 34, FontStyles.Normal);
        Stretch(instrText.rectTransform, 60, 60, 40, 170);
        var beginButton = CreateButton(instrPanel, "Begin Button", "Begin", ButtonColor, 40);
        Bottom((RectTransform)beginButton.transform, 50, 320, 90);

        // ---------------------------------------------------------- Questionnaire panel
        RectTransform questPanel = ResetPanel(canvas.transform, "Questionnaire Panel");
        var questText = Text(questPanel, "Questionnaire Text", "(questionnaire message is filled in at runtime)", 38, FontStyles.Normal);
        Stretch(questText.rectTransform, 60, 60, 60, 170);
        var continueButton = CreateButton(questPanel, "Continue Button", "Continue", ButtonColor, 40);
        Bottom((RectTransform)continueButton.transform, 50, 420, 90);

        // Only the ID screen visible while editing (RoundManager switches them at runtime).
        SetActive(idPanel.gameObject, true);
        SetActive(instrPanel.gameObject, false);
        SetActive(questPanel.gameObject, false);

        // ---------------------------------------------------------- RoundManager fields
        Undo.RecordObject(rm, "Wire RoundManager");
        rm.menuCanvas = canvas;
        rm.idPanel = idPanel.gameObject;
        rm.idKeypad = keypad;
        rm.idStartButton = startButton;
        rm.idErrorText = error;
        rm.instructionsPanel = instrPanel.gameObject;
        rm.instructionsText = instrText;
        rm.beginButton = beginButton;
        rm.questionnairePanel = questPanel.gameObject;
        rm.questionnaireText = questText;
        rm.continueButton = continueButton;
        rm.continueButtonLabel = continueButton.GetComponentInChildren<TMP_Text>();

        if (rm.hudText == null)
        {
            rm.hudText = FindText("Items left");
            notes.Add(rm.hudText != null ? "HUD Text -> 'Items left'" : "HUD Text not found: assign it by hand");
        }
        if (rm.collectablePrefab == null)
        {
            rm.collectablePrefab = AssetDatabase.LoadAssetAtPath<Collectable>(CollectablePrefabPath);
            if (rm.collectablePrefab == null) notes.Add("Collectable Prefab not found: assign it by hand");
        }
        if (rm.padMaterial == null)
            rm.padMaterial = AssetDatabase.LoadAssetAtPath<Material>(PadMaterialPath);
        EditorUtility.SetDirty(rm);

        CheckEventSystem(notes);

        EditorSceneManager.MarkSceneDirty(rm.gameObject.scene);
        Undo.CollapseUndoOperations(undoGroup);
        Selection.activeGameObject = canvas.gameObject;

        Debug.Log("[ExperimentUIBuilder] Done. " + (notes.Count > 0 ? string.Join(" | ", notes) : ""));
        EditorUtility.DisplayDialog("Build Experiment UI",
            "Done. Save the scene (Ctrl+S) to keep it.\n\n" + string.Join("\n", notes), "OK");
    }

    // ------------------------------------------------------------------ HUD text style

    const string HudMaterialPath = "Assets/Materials/TMP_HUD_Border.mat";

    /// <summary>
    /// Gives the HUD text a black border OUTSIDE the letters (TMP underlay with no offset) and makes it bold.
    /// Uses its own material, so other texts with the same font are not affected.
    /// Run again to re-apply; tweak "Underlay > Dilate" on Assets/Materials/TMP_HUD_Border.mat for thickness.
    /// </summary>
    [MenuItem("Tools/Soft Walls/Style HUD Text (outer border)")]
    public static void StyleHudText()
    {
        var rm = Object.FindAnyObjectByType<RoundManager>(FindObjectsInactive.Include);
        TMP_Text text = rm != null && rm.hudText != null ? rm.hudText : FindText("Items left");
        if (text == null)
        {
            EditorUtility.DisplayDialog("Style HUD Text", "Couldn't find the HUD text (RoundManager > Hud Text, or an object named 'Items left').", "OK");
            return;
        }

        var mat = AssetDatabase.LoadAssetAtPath<Material>(HudMaterialPath);
        if (mat == null)
        {
            // Copy of the text's current font material, so it keeps the right font atlas.
            mat = new Material(text.fontSharedMaterial) { name = "TMP_HUD_Border" };
            if (!AssetDatabase.IsValidFolder("Assets/Materials")) AssetDatabase.CreateFolder("Assets", "Materials");
            AssetDatabase.CreateAsset(mat, HudMaterialPath);
        }

        if (!mat.HasProperty("_UnderlayDilate"))
        {
            EditorUtility.DisplayDialog("Style HUD Text",
                $"The shader '{mat.shader.name}' has no underlay. Switch the material to 'TextMeshPro/Distance Field' or 'TextMeshPro/Mobile/Distance Field' and run this again.", "OK");
            return;
        }

        Undo.RecordObject(mat, "HUD border material");
        mat.EnableKeyword("UNDERLAY_ON");
        mat.SetColor("_UnderlayColor", Color.black);
        mat.SetFloat("_UnderlayOffsetX", 0f);   // no offset = border all around, not a drop shadow
        mat.SetFloat("_UnderlayOffsetY", 0f);
        mat.SetFloat("_UnderlayDilate", 0.5f);  // thickness
        mat.SetFloat("_UnderlaySoftness", 0f);  // crisp edge
        EditorUtility.SetDirty(mat);

        Undo.RecordObject(text, "HUD text style");
        text.fontSharedMaterial = mat;
        text.fontStyle |= FontStyles.Bold;
        EditorUtility.SetDirty(text);

        EditorSceneManager.MarkSceneDirty(text.gameObject.scene);
        AssetDatabase.SaveAssets();
        Selection.activeObject = text.gameObject;

        EditorUtility.DisplayDialog("Style HUD Text",
            "Done. Save the scene (Ctrl+S).\n\nBorder thickness: select Assets/Materials/TMP_HUD_Border and change Underlay > Dilate (about 0.3 to 0.6).", "OK");
    }

    // ------------------------------------------------------------------ canvas & panels

    static Canvas SetupCanvas(List<string> notes)
    {
        Canvas canvas = null;
        foreach (var c in SceneComponents<Canvas>())
            if (c.name == "Menu Canvas") { canvas = c; break; }

        if (canvas == null)
        {
            var go = new GameObject("Menu Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            Undo.RegisterCreatedObjectUndo(go, "Create Menu Canvas");
            go.layer = UILayer;
            canvas = go.GetComponent<Canvas>();
            notes.Add("Created 'Menu Canvas'");
        }

        Undo.RecordObject(canvas, "Canvas");
        canvas.renderMode = RenderMode.WorldSpace;
        SetActive(canvas.gameObject, true);

        var rt = (RectTransform)canvas.transform;
        Undo.RecordObject(rt, "Canvas rect");
        rt.sizeDelta = new Vector2(1000, 800);
        rt.localScale = Vector3.one * 0.001f;
        if (rt.position == Vector3.zero) rt.position = new Vector3(0f, 1.4f, 1.2f); // runtime placement overrides this

        var gr = canvas.GetComponent<GraphicRaycaster>();
        if (gr != null) Undo.DestroyObjectImmediate(gr);
        if (canvas.GetComponent<TrackedDeviceGraphicRaycaster>() == null)
            Undo.AddComponent<TrackedDeviceGraphicRaycaster>(canvas.gameObject);

        return canvas;
    }

    static RectTransform ResetPanel(Transform canvas, string name)
    {
        Transform t = canvas.Find(name);
        RectTransform rt;
        if (t == null)
        {
            rt = CreateUI(name, canvas);
        }
        else
        {
            rt = (RectTransform)t;
            for (int i = rt.childCount - 1; i >= 0; i--)
                Undo.DestroyObjectImmediate(rt.GetChild(i).gameObject);
        }

        Undo.RecordObject(rt, "Panel rect");
        Stretch(rt, 0, 0, 0, 0);
        rt.localScale = Vector3.one;
        rt.localRotation = Quaternion.identity;
        rt.localPosition = Vector3.zero;

        var img = rt.GetComponent<Image>();
        if (img == null) img = Undo.AddComponent<Image>(rt.gameObject);
        Undo.RecordObject(img, "Panel image");
        img.color = PanelColor;
        img.sprite = null;
        img.raycastTarget = true;
        return rt;
    }

    static void CheckEventSystem(List<string> notes)
    {
        var es = Object.FindAnyObjectByType<EventSystem>(FindObjectsInactive.Include);
        if (es == null)
        {
            var go = new GameObject("EventSystem", typeof(EventSystem), typeof(XRUIInputModule));
            Undo.RegisterCreatedObjectUndo(go, "Create EventSystem");
            notes.Add("Created EventSystem with XR UI Input Module");
            return;
        }
        if (es.GetComponent<XRUIInputModule>() == null)
            notes.Add("WARNING: EventSystem has no XR UI Input Module, so controller rays won't click buttons");
    }

    // ------------------------------------------------------------------ key prefab

    static Button GetOrCreateKeyPrefab(List<string> notes)
    {
        var existing = AssetDatabase.LoadAssetAtPath<Button>(KeyPrefabPath);
        if (existing != null) return existing;

        if (!AssetDatabase.IsValidFolder("Assets/Prefabs")) AssetDatabase.CreateFolder("Assets", "Prefabs");
        if (!AssetDatabase.IsValidFolder("Assets/Prefabs/UI")) AssetDatabase.CreateFolder("Assets/Prefabs", "UI");

        var temp = BuildButtonObject("KeypadKey", "0", KeyColor, 44);
        ((RectTransform)temp.transform).sizeDelta = new Vector2(130, 85);
        var prefab = PrefabUtility.SaveAsPrefabAsset(temp, KeyPrefabPath);
        Object.DestroyImmediate(temp);
        notes.Add("Created " + KeyPrefabPath);
        return prefab.GetComponent<Button>();
    }

    // ------------------------------------------------------------------ element helpers

    static RectTransform CreateUI(string name, Transform parent)
    {
        var go = new GameObject(name, typeof(RectTransform));
        Undo.RegisterCreatedObjectUndo(go, "Create " + name);
        go.layer = UILayer;
        go.transform.SetParent(parent, false);
        return (RectTransform)go.transform;
    }

    static TextMeshProUGUI Text(Transform parent, string name, string content, float size, FontStyles style)
    {
        var rt = CreateUI(name, parent);
        var t = rt.gameObject.AddComponent<TextMeshProUGUI>();
        ConfigureText(t, content, size, style);
        return t;
    }

    static void ConfigureText(TextMeshProUGUI t, string content, float size, FontStyles style)
    {
        t.text = content;
        t.fontSize = size;
        t.fontStyle = style;
        t.color = Color.white;
        t.alignment = TextAlignmentOptions.Center;
        t.textWrappingMode = TextWrappingModes.Normal;
        t.raycastTarget = false;
    }

    static Image AddImage(GameObject go, Color color)
    {
        var img = go.AddComponent<Image>();
        img.color = color;
        img.sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");
        img.type = Image.Type.Sliced;
        return img;
    }

    static Button CreateButton(Transform parent, string name, string label, Color color, float fontSize)
    {
        var go = BuildButtonObject(name, label, color, fontSize);
        Undo.RegisterCreatedObjectUndo(go, "Create " + name);
        go.transform.SetParent(parent, false);
        return go.GetComponent<Button>();
    }

    /// <summary>Button object (Image + Button + TMP label child), not yet parented or registered for undo.</summary>
    static GameObject BuildButtonObject(string name, string label, Color color, float fontSize)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.layer = UILayer;
        var img = AddImage(go, color);

        var button = go.AddComponent<Button>();
        button.targetGraphic = img;
        var colors = button.colors;
        colors.normalColor = Color.white;
        colors.highlightedColor = new Color(0.82f, 0.9f, 1f);
        colors.selectedColor = Color.white;
        colors.pressedColor = new Color(0.65f, 0.65f, 0.7f);
        colors.fadeDuration = 0.08f;
        button.colors = colors;

        var labelGo = new GameObject("Label", typeof(RectTransform));
        labelGo.layer = UILayer;
        labelGo.transform.SetParent(go.transform, false);
        var t = labelGo.AddComponent<TextMeshProUGUI>();
        ConfigureText(t, label, fontSize, FontStyles.Bold);
        Stretch((RectTransform)labelGo.transform, 0, 0, 0, 0);
        return go;
    }

    static TMP_Text FindText(string objectName)
    {
        foreach (var t in SceneComponents<TMP_Text>())
            if (t.name == objectName) return t;
        return null;
    }

    /// <summary>All components of type T in the open scene, including inactive objects.</summary>
    static IEnumerable<T> SceneComponents<T>() where T : Component
    {
        foreach (var root in EditorSceneManager.GetActiveScene().GetRootGameObjects())
            foreach (var c in root.GetComponentsInChildren<T>(true))
                yield return c;
    }

    static void SetActive(GameObject go, bool active)
    {
        if (go.activeSelf == active) return;
        Undo.RecordObject(go, "Set active");
        go.SetActive(active);
    }

    // ------------------------------------------------------------------ layout helpers (pixels on a 1000 x 800 canvas)

    /// <summary>Centered horizontally, 'y' pixels down from the top edge.</summary>
    static void Top(RectTransform rt, float y, float w, float h)
    {
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.anchoredPosition = new Vector2(0f, -y);
        rt.sizeDelta = new Vector2(w, h);
    }

    /// <summary>Centered horizontally, 'y' pixels up from the bottom edge.</summary>
    static void Bottom(RectTransform rt, float y, float w, float h)
    {
        rt.anchorMin = rt.anchorMax = new Vector2(0.5f, 0f);
        rt.pivot = new Vector2(0.5f, 0f);
        rt.anchoredPosition = new Vector2(0f, y);
        rt.sizeDelta = new Vector2(w, h);
    }

    /// <summary>Fills the parent with the given margins.</summary>
    static void Stretch(RectTransform rt, float left, float right, float top, float bottom)
    {
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.pivot = new Vector2(0.5f, 0.5f);
        rt.offsetMin = new Vector2(left, bottom);
        rt.offsetMax = new Vector2(-right, -top);
    }
}
#endif
