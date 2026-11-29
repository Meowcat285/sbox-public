using Borealis.Backend;
using Sandbox.BorealisLab.Maps;

namespace BorealisGpuTests;

/// <summary>
/// borealislab -passes' totals (<see cref="PassTotals"/>): a pass timed inside another (light binning inside its view's
/// setup) has its own row, and the time in timed passes counts the outer one only.
/// </summary>
[TestClass]
public class PassTotalsTests
{
	static PassTimer.Timing Pass( string name, double start, double end ) => new( name, PassTimer.ScopeKind.Pass, start, end, default, default );

	[TestMethod]
	public void NestedPassesCountOnceInTheTotal()
	{
		var totals = new PassTotals();
		totals.Add( [Pass( "Setup", 0.0, 1.0 ), Pass( "Light binning", 0.5, 0.7 ), Pass( "Opaque", 1.0, 3.0 )] );

		Assert.AreEqual( 3.0, totals.MsInPasses, 1e-9, "setup's 1.0 ms with binning's 0.2 inside it, and opaque's 2.0" );
		var ms = totals.MsPerName();
		Assert.AreEqual( 0.2, ms["Light binning"], 1e-9, "binning keeps its own row" );
		Assert.AreEqual( 1.0, ms["Setup"], 1e-9 );
	}
}
