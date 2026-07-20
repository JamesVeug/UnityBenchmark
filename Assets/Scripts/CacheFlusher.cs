using UnityEngine;

/// <summary>
/// Evicts the CPU data caches (L1/L2/L3) between benchmark passes so a workload is
/// measured against cold memory instead of its own L1-resident working set.
///
/// Why this exists: the loop benchmarks size their data to stay hot in L1 (≈4 KB),
/// which deliberately removes the memory subsystem from the measurement. That makes
/// value-vs-reference iteration (struct vs class) look nearly identical, because the
/// class's extra dependent load still lands in L1. A struct's real advantage only
/// appears once that load becomes a cache miss. Calling <see cref="Flush"/> in the
/// UNTIMED seam between passes forces every level of cache to be reloaded from RAM on
/// the next pass, surfacing that miss cost.
///
/// How it works: it streams a write through a scratch buffer larger than the largest
/// L3 we target. Writing (not just reading) every cache line marks the line dirty, so
/// it must be written back to RAM, which guarantees the benchmark's lines are evicted
/// from all levels rather than merely shared. Because the buffer exceeds L3, by the
/// time the loop finishes every earlier line — including the benchmark's working set —
/// has been pushed out to main memory.
///
/// Constraints: this is deliberately plain managed array code — no hardware intrinsics
/// (CLFLUSH/prefetch) and no SDK dependencies — so it compiles and runs identically
/// across Unity's IL2CPP, Mono and CoreCLR backends at any API compatibility level.
///
/// Cost: the flush itself is real work (~1 write per cache line over the whole buffer),
/// so it must be called OUTSIDE the timed region — never inside the measured loop body —
/// or it will swamp the signal it is meant to expose.
/// </summary>
public static class CacheFlusher
{
	// Sized to exceed the largest L3 we expect to flush. Mainstream desktop L3 tops out
	// around 32 MB; 64 MB clears it with headroom. Bump this above a large server / X3D
	// L3 (96 MB+) if targeting those parts, at the cost of a bigger resident buffer.
	private const int k_bufferBytes = 64 * 1024 * 1024;

	// 64-byte cache line ÷ 4-byte int = 16 ints per line. Touching one int per line is
	// enough to dirty (and therefore evict) the whole line, so we stride by 16.
	private const int k_intsPerCacheLine = 16;

	// Reused across calls so the flush never allocates and never adds GC pressure to a
	// run. readonly => stable address; the first call also faults the pages in.
	private static readonly int[] s_buffer = new int[k_bufferBytes / sizeof(int)];

	// Consumes the reads so the JIT cannot prove the loop is dead and elide the whole
	// flush. Static to match the harness's existing dead-store-defeating sink pattern.
	private static int s_sink;

	/// <summary>
	/// Dirties and evicts the CPU/RAM caches by writing through a buffer larger than L3.
	/// Call between timed iterations, in the untimed seam, so the following pass starts
	/// from cold memory. Returns nothing; the work is the side effect.
	/// </summary>
	public static void Flush()
	{
		if(Application.isEditor)
			return;
		
		int[] buffer = s_buffer;
		int acc = s_sink;

		// One write per cache line: the store dirties the line (forcing a write-back and
		// thus eviction); the read folds into 'acc' so the store can't be optimised away.
		for (int i = 0; i < buffer.Length; i += k_intsPerCacheLine)
		{
			buffer[i]++;
			acc += buffer[i];
		}

		s_sink = acc;
	}
}
