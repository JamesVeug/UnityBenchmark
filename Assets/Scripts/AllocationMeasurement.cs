using System;
using UnityEngine;
using UnityEngine.Scripting;

/// <summary>
/// Measures the managed bytes a workload allocates, for the benchmark harness.
///
/// Why not <c>GC.GetAllocatedBytesForCurrentThread()</c>? Unity's scripting
/// backends (both Mono and IL2CPP) use the non-generational Boehm GC, which does
/// not implement that API — it always returns 0, so every row reported zero.
///
/// Instead we suspend the GC for the duration of the workload and read the
/// managed-heap size either side. With collection disabled the heap can only
/// grow, so the delta is exactly the bytes the workload allocated — no
/// collection can run mid-measurement and corrupt the figure. This works in
/// release player builds, unlike the Profiler GC.Alloc counters which require a
/// development build.
///
/// Because the GC is held off for the whole pass, a workload that allocates
/// heavily at a high iteration count keeps all of that memory live transiently;
/// the prior suspension state is restored as soon as the pass ends.
///
/// Two suspension mechanisms are tried, in order:
///
///   1. <see cref="GarbageCollector"/>'s <c>GCMode</c> — works on Mono and
///      IL2CPP (the Boehm GC). Unity's CoreCLR player throws
///      <see cref="InvalidOperationException"/> from the GCMode setter
///      ("Setting garbage collector mode is not supported on this platform"),
///      since that Unity-specific wrapper isn't implemented for CoreCLR.
///   2. <c>GC.TryStartNoGCRegion</c> — the standard BCL no-GC-region API, tried
///      as a fallback when GCMode is rejected. It reserves a fixed byte budget
///      (see <see cref="k_noGcRegionBytes"/>) and genuinely disables collection
///      until that budget is exceeded or the region is ended, which is the
///      closest CoreCLR equivalent of what GCMode.Disabled gives Mono/IL2CPP —
///      as opposed to leaving collection on, which lets CoreCLR's real
///      generational GC run mid-measurement and lets heap-segment growth (which
///      happens in coarse chunks, not byte-for-byte with each allocation)
///      perturb the delta.
///
/// If neither is supported, or the reserved budget is exceeded mid-pass (which
/// ends the no-GC region early), the workload just runs with collection left on
/// instead of crashing the whole run; the measured figure can then be perturbed
/// by a mid-measurement collection, but that beats producing no results at all.
///
/// On CoreCLR, entering/using a no-GC region carries its own small fixed cost:
/// the GC hands the thread its allocation buffer in coarse chunks (not
/// byte-for-byte), so <see cref="MeasureRaw"/> observed a delta of several KB
/// even for workloads that allocate nothing at all — the same floor on every
/// case, present under <see cref="Suspension.NoGCRegion"/> but not
/// <see cref="Suspension.GCMode"/> (Mono/IL2CPP never call
/// TryStartNoGCRegion). <see cref="Measure"/> calibrates this out once per
/// process by measuring a no-op workload through the exact same path and
/// subtracting that baseline from every real measurement.
/// </summary>
public static class AllocationMeasurement
{
	// Byte budget reserved by GC.TryStartNoGCRegion on backends that reject
	// GCMode (CoreCLR). Sized generously above the worst-case single measurement
	// pass (m_iterations passes over up to a few thousand elements) rather than
	// estimated per-workload, so one fixed constant covers every case.
	private const long k_noGcRegionBytes = 512L * 1024 * 1024;

	// Cached once per process after the first attempt, so a backend that can't
	// suspend the GC one way doesn't pay for (and log) a failed attempt on
	// every case.
	private static bool? s_gcModeSupported;
	private static bool? s_noGcRegionSupported;

	// Fixed per-call overhead of the suspend/measure/resume path itself (see the
	// class summary), measured once against a no-op workload and subtracted from
	// every subsequent Measure() result. Null until the first Measure() call.
	private static long? s_baselineBytes;

	private static readonly Action k_emptyWorkload = () => { };

	private enum Suspension
	{
		None,
		GCMode,
		NoGCRegion,
	}

	/// <summary>
	/// Runs <paramref name="workload"/> with automatic collection suspended
	/// (where supported) and returns the managed bytes it allocated, net of the
	/// fixed measurement-harness overhead (see the class summary).
	/// </summary>
	public static long Measure(Action workload)
	{
		if (s_baselineBytes == null)
		{
			long baseline = MeasureRaw(k_emptyWorkload);
			s_baselineBytes = baseline;
			Debug.Log($"[AllocationMeasurement] Calibrated measurement-harness baseline: {baseline:N0} bytes.");
		}

		long adjusted = MeasureRaw(workload) - s_baselineBytes.Value;
		return adjusted > 0 ? adjusted : 0;
	}

	// Settles the heap, suspends collection (where supported), runs workload once
	// and returns the raw before/after heap-size delta — including whatever fixed
	// overhead the suspension mechanism itself adds. Measure() calibrates that
	// overhead out via a no-op call to this method.
	private static long MeasureRaw(Action workload)
	{
		// Settle the heap so the baseline isn't perturbed by earlier garbage.
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		Suspension suspension = TrySuspendGC(out GarbageCollector.Mode previousMode);
		try
		{
			long before = GC.GetTotalMemory(false);
			workload();
			long after = GC.GetTotalMemory(false);
			return after - before;
		}
		finally
		{
			EndSuspension(suspension, previousMode);
		}
	}

#if UNITY_EDITOR
	private static Suspension TrySuspendGC(out GarbageCollector.Mode previousMode)
	{
		previousMode = default;
		return Suspension.None;
	}

	private static void EndSuspension(Suspension suspension, GarbageCollector.Mode previousMode)
	{
	}
#else
	private static Suspension TrySuspendGC(out GarbageCollector.Mode previousMode)
	{
		// Reading the current mode is unaffected by backends that reject setting
		// it (see the CoreCLR case below), so this is always safe.
		previousMode = GarbageCollector.GCMode;

		if (s_gcModeSupported != false)
		{
			try
			{
				GarbageCollector.GCMode = GarbageCollector.Mode.Disabled;
				s_gcModeSupported = true;
				return Suspension.GCMode;
			}
			catch (InvalidOperationException ex)
			{
				s_gcModeSupported = false;
				Debug.LogWarning($"[AllocationMeasurement] GCMode.Disabled unsupported ({ex.Message}); falling back to GC.TryStartNoGCRegion.");
			}
		}

		if (s_noGcRegionSupported != false)
		{
			try
			{
				if (GC.TryStartNoGCRegion(k_noGcRegionBytes))
				{
					s_noGcRegionSupported = true;
					return Suspension.NoGCRegion;
				}
				s_noGcRegionSupported = false;
				Debug.LogWarning(
					"[AllocationMeasurement] GC.TryStartNoGCRegion returned false " +
					$"(could not reserve {k_noGcRegionBytes / (1024 * 1024)} MB); " +
					"allocation figures will run with collection enabled and may be perturbed by mid-measurement GCs.");
			}
			catch (Exception ex)
			{
				// TryStartNoGCRegion's exception surface (ArgumentOutOfRangeException,
				// InsufficientMemoryException, InvalidOperationException, ...) isn't
				// worth enumerating precisely on a backend as early-access as Unity's
				// CoreCLR player — any failure here just means this fallback isn't
				// usable, so it's cached off and the workload runs unsuspended instead
				// of crashing the whole run.
				s_noGcRegionSupported = false;
				Debug.LogWarning(
					$"[AllocationMeasurement] GC.TryStartNoGCRegion threw ({ex.GetType().Name}: {ex.Message}); " +
					"allocation figures will run with collection enabled and may be perturbed by mid-measurement GCs.");
			}
		}

		return Suspension.None;
	}

	private static void EndSuspension(Suspension suspension, GarbageCollector.Mode previousMode)
	{
		switch (suspension)
		{
			case Suspension.GCMode:
				GarbageCollector.GCMode = previousMode;
				break;

			case Suspension.NoGCRegion:
				try
				{
					GC.EndNoGCRegion();
				}
				catch (InvalidOperationException)
				{
					// The runtime already exited the region itself — the workload
					// exceeded the reserved budget, which forces an implicit exit
					// (and a blocking collection) before the pass even finishes.
					// Nothing left to undo.
				}
				break;
		}
	}
#endif
}
