using UnityEngine;

public interface ICustomComponent
{
	public Transform CachedTransform { get; }
	public GameObject CachedGameObject { get; }
	public int CachedInstanceID { get; }
#if UNITY_6000_0_OR_NEWER
	public EntityId CachedEntityID { get; }
#endif
}
