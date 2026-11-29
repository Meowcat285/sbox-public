using Borealis;
using System;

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

	[TestMethod]
	public void PhysicalCoresAreCountedOnWindows()
	{
		if ( !OperatingSystem.IsWindows() ) return;
		Assert.IsTrue( CpuCores.Physical > 0 && CpuCores.Physical <= Environment.ProcessorCount, $"{CpuCores.Physical} cores of {Environment.ProcessorCount} processors" );
	}
}
