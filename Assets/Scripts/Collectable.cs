using System;
using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Interactables;

/// <summary>
/// An item the participant collects by grabbing it (grip button) or just touching it.
/// Put this on the collectable prefab together with a Collider.
/// An XRSimpleInteractable is added automatically if the prefab has no interactable.
/// The item doesn't move or fall: it floats and spins until collected, then disappears.
/// </summary>
[RequireComponent(typeof(Collider))]
public class Collectable : MonoBehaviour
{
    public enum CollectTrigger { Grab, Touch }

    [Tooltip("Grab = reach and press grip. Touch = collected as soon as the hand reaches it.")]
    public CollectTrigger collectOn = CollectTrigger.Grab;

    [Tooltip("Degrees per second; makes items easier to notice. 0 = no spin.")]
    public float spinSpeed = 45f;

    /// <summary>Set by RoundManager.</summary>
    public int SlotIndex { get; set; }
    public bool IsNearWall { get; set; }

    public event Action<Collectable> Collected;

    XRBaseInteractable interactable;
    bool collected;

    void Awake()
    {
        interactable = GetComponent<XRBaseInteractable>();
        if (interactable == null) interactable = gameObject.AddComponent<XRSimpleInteractable>();
    }

    void OnEnable()
    {
        interactable.selectEntered.AddListener(OnSelect);
        interactable.hoverEntered.AddListener(OnHover);
    }

    void OnDisable()
    {
        interactable.selectEntered.RemoveListener(OnSelect);
        interactable.hoverEntered.RemoveListener(OnHover);
    }

    void Update()
    {
        if (spinSpeed != 0f) transform.Rotate(0f, spinSpeed * Time.deltaTime, 0f, Space.World);
    }

    void OnSelect(SelectEnterEventArgs _) { if (collectOn == CollectTrigger.Grab) Collect(); }
    void OnHover(HoverEnterEventArgs _)   { if (collectOn == CollectTrigger.Touch) Collect(); }

    void Collect()
    {
        if (collected) return;
        collected = true;
        Collected?.Invoke(this);
        gameObject.SetActive(false); // lets XRI release it cleanly
        Destroy(gameObject, 0.1f);
    }
}
