using Borealis;
using System;
using System.IO;
using System.Linq;

namespace BorealisTests;

/// <summary>
/// How many pool threads a frame records on: with SMT, fewer than the logical processors, so two workers don't share a core.
/// Six cores with SMT (bench-low's i9-9900K as set up) record on four; four cores on three; unknown cores, no SMT or many
/// cores as before.
/// </summary>
[TestClass]
public class RecordThreadsTests
{
	[TestMethod]
	[DataRow( 12, 6, 4 )]
	[DataRow( 16, 8, 6 )]
	[DataRow( 8, 4, 3 )]
	[DataRow( 32, 16, 8 )]
	[DataRow( 12, 0, 8 )]
	[DataRow( 4, 4, 3 )]
	[DataRow( 1, 1, 1 )]
	public void RecordThreadsLeaveCoresWithSmt( int logical, int physical, int expected )
	{
		Assert.AreEqual( expected, FrameRecorder.RecordThreads( logical, physical ) );
	}

	/// <summary>
	/// A frame wakes the fewest workers whose schedule ends no later than every worker's: none beyond what keeps up
	/// with this thread's own segments, all of them when every one brings the end forward, never more than there are segments.
	/// </summary>
	[TestMethod]
	public void RecordThreadsKeepUpWithTheRenderThread()
	{
		// Eight segments of 0.1 ms beside 0.4 ms of this thread's own: two workers finish with it, more end no sooner
		Assert.AreEqual( 2, FrameRecorder.RecordThreadsFor( Enumerable.Repeat( 0.1, 8 ).ToArray(), 0.4, 8 ) );

		// Nothing of its own: it claims beside the workers, so seven and this thread record sixteen as fast as eight would
		Assert.AreEqual( 7, FrameRecorder.RecordThreadsFor( Enumerable.Repeat( 0.1, 16 ).ToArray(), 0, 8 ) );
		Assert.AreEqual( 8, FrameRecorder.RecordThreadsFor( Enumerable.Repeat( 0.1, 18 ).ToArray(), 0, 8 ) );

		// One long segment sets the end: this thread records the rest beside it
		Assert.AreEqual( 1, FrameRecorder.RecordThreadsFor( new[] { 1.0, 0.2, 0.2, 0.2 }, 0.1, 8 ) );

		// No more workers than segments, none without any
		Assert.AreEqual( 2, FrameRecorder.RecordThreadsFor( new[] { 0.3, 0.3, 0.3 }, 0, 8 ) );
		Assert.AreEqual( 3, FrameRecorder.RecordThreadsFor( new[] { 0.3, 0.3, 0.3 }, 0.3, 8 ) );
		Assert.AreEqual( 0, FrameRecorder.RecordThreadsFor( ReadOnlySpan<double>.Empty, 0.5, 8 ) );
	}

	[TestMethod]
	public void PhysicalCoresAreCounted()
	{
		if ( !OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() ) return;
		Assert.IsTrue( CpuCores.Physical > 0 && CpuCores.Physical <= Environment.ProcessorCount, $"{CpuCores.Physical} cores of {Environment.ProcessorCount} processors" );
	}

	[TestMethod]
	public void LinuxCpuListsAreRead()
	{
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3, 8, 10, 11 }, CpuCores.CpuList( "0-3,8,10-11\n" ) );
		CollectionAssert.AreEqual( new[] { 5 }, CpuCores.CpuList( "5" ) );
	}

	/// <summary>
	/// On Linux (the Steam Deck), cores are the distinct sets of SMT siblings among the CPUs the process may run on: four cores
	/// with two threads each count four whether siblings are numbered next to each other or a core count apart, and only the
	/// cores of the allowed CPUs count.
	/// </summary>
	[TestMethod]
	[DataRow( "adjacent", 8, 4 )]
	[DataRow( "apart", 8, 4 )]
	[DataRow( "adjacent", 4, 2 )]
	[DataRow( "apart", 4, 4 )]
	[DataRow( "none", 4, 4 )]
	public void LinuxCoresAreTheSetsOfSiblings( string numbering, int allowed, int expected )
	{
		var root = Path.Combine( Path.GetTempPath(), $"borealis-cpu-{Guid.NewGuid():N}" );
		try
		{
			for ( int cpu = 0; cpu < 8; cpu++ )
			{
				var topology = Path.Combine( root, $"cpu{cpu}", "topology" );
				Directory.CreateDirectory( topology );
				var siblings = numbering switch
				{
					"adjacent" => $"{cpu & ~1}-{cpu | 1}",
					"apart" => $"{cpu % 4},{cpu % 4 + 4}",
					_ => $"{cpu}",
				};
				File.WriteAllText( Path.Combine( topology, cpu % 2 == 0 ? "core_cpus_list" : "thread_siblings_list" ), siblings + "\n" );
			}

			Assert.AreEqual( expected, CpuCores.CountLinux( root, Enumerable.Range( 0, allowed ) ) );
		}
		finally
		{
			Directory.Delete( root, true );
		}
	}

	[TestMethod]
	public void LinuxCoresAreUnknownWithoutTheTopology()
	{
		Assert.AreEqual( 0, CpuCores.CountLinux( Path.Combine( Path.GetTempPath(), $"borealis-no-cpu-{Guid.NewGuid():N}" ), [0, 1] ) );
	}
}
