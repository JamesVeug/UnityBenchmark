using UnityEngine;

// Dedicated marker component for the HierarchyGetComponent "Destroyed" benchmark
// variation: one instance is attached then immediately DestroyImmediate()'d per
// depth (see AHierarchyGetBaseBenchmark.PostCreatedCases), producing Unity's
// classic fake-null reference. It exists solely as this one-off probe target — no
// other node in the hierarchy ever carries it — so a GetComponent/InChildren/
// InParent search for it can only ever find the destroyed instance, never a real
// unrelated hit.
public class DestroyedProbeMonoBehaviour : MonoBehaviour, IDestroyedProbe
{

}
