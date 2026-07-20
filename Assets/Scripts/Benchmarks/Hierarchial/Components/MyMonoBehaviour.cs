using System;
using UnityEngine;

public class MyMonoBehaviour : MonoBehaviour, ICustomComponent
{
	public static readonly Type[] Types = new Type[]
	{
		typeof(MyMonoBehaviour),
		typeof(MyMonoBehaviour2),
		typeof(MyMonoBehaviour3),
		typeof(MyMonoBehaviour4),
		typeof(MyMonoBehaviour5),
		typeof(MyMonoBehaviour6),
		typeof(MyMonoBehaviour7),
		typeof(MyMonoBehaviour8),
		typeof(MyMonoBehaviour9),
		typeof(MyMonoBehaviour10),
		typeof(MyMonoBehaviour11),
		typeof(MyMonoBehaviour12),
		typeof(MyMonoBehaviour13),
		typeof(MyMonoBehaviour14),
		typeof(MyMonoBehaviour15),
		typeof(MyMonoBehaviour16),
		typeof(MyMonoBehaviour17),
		typeof(MyMonoBehaviour18),
		typeof(MyMonoBehaviour19),
		typeof(MyMonoBehaviour20),
	};

	public GameObject CachedGameObject { get; set; }
	public Transform CachedTransform { get; set; }

	public int CachedInstanceID { get; set; }
	
#if UNITY_6000_0_OR_NEWER
	public EntityId CachedEntityID { get; set; }
#endif
	
	private void Awake()
	{
		CachedGameObject = gameObject;
		CachedTransform = transform;
#if !UNITY_6000_7_OR_NEWER
		CachedInstanceID = GetInstanceID();
#endif
		
#if UNITY_6000_0_OR_NEWER
		CachedEntityID = GetEntityId();
#endif
	}
}
