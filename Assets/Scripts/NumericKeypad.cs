using System;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

/// <summary>
/// On-screen number pad for typing the participant ID in VR (pointing + trigger).
/// Builds its 12 keys at runtime from one button prefab:
///     1 2 3
///     4 5 6
///     7 8 9
///   Del 0 Clear
/// Put a GridLayoutGroup (3 columns) on the key container so the keys line up.
/// In the editor you can also type with the keyboard number keys and Backspace.
/// </summary>
public class NumericKeypad : MonoBehaviour
{
    [Tooltip("A UI Button (TextMeshPro) used as the template for every key.")]
    public Button keyPrefab;
    [Tooltip("Parent for the keys (should have a GridLayoutGroup with 3 columns).")]
    public Transform keyContainer;
    [Tooltip("Text that shows what has been typed so far.")]
    public TMP_Text display;
    public int maxLength = 4;
    public string placeholder = "_ _ _";

    public string Value { get; private set; } = "";
    public event Action<string> Changed;

    static readonly string[] Keys = { "1", "2", "3", "4", "5", "6", "7", "8", "9", "Del", "0", "Clear" };
    static readonly Key[] DigitKeys =
    {
        Key.Digit0, Key.Digit1, Key.Digit2, Key.Digit3, Key.Digit4,
        Key.Digit5, Key.Digit6, Key.Digit7, Key.Digit8, Key.Digit9
    };

    void Awake()
    {
        BuildKeys();
        Refresh();
    }

    void Update()
    {
#if UNITY_EDITOR
        var kb = Keyboard.current;
        if (kb == null) return;
        for (int i = 0; i < DigitKeys.Length; i++)
            if (kb[DigitKeys[i]].wasPressedThisFrame) Press(i.ToString());
        if (kb.backspaceKey.wasPressedThisFrame) Press("Del");
#endif
    }

    void BuildKeys()
    {
        if (keyPrefab == null || keyContainer == null)
        {
            Debug.LogError("[NumericKeypad] Assign the key prefab and the key container.");
            return;
        }
        foreach (string k in Keys)
        {
            var button = Instantiate(keyPrefab, keyContainer);
            button.gameObject.SetActive(true);
            button.name = "Key_" + k;
            var label = button.GetComponentInChildren<TMP_Text>();
            if (label != null) label.text = k;
            string key = k;
            button.onClick.AddListener(() => Press(key));
        }
    }

    public void Press(string key)
    {
        if (key == "Del") { if (Value.Length > 0) Value = Value.Substring(0, Value.Length - 1); }
        else if (key == "Clear") Value = "";
        else if (Value.Length < maxLength) Value += key;
        Refresh();
    }

    public void Clear()
    {
        Value = "";
        Refresh();
    }

    void Refresh()
    {
        if (display != null) display.text = Value.Length > 0 ? Value : placeholder;
        Changed?.Invoke(Value);
    }
}