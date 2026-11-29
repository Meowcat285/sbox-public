using Editor;
using Sandbox.Clutter;
using System;
using System.Collections.Generic;

namespace EditorTests;

/// <summary>
/// The Clutter tool's brush (<see cref="ClutterSpray"/>) on scattered points, without a scene: the circle and its falloff,
/// opacity spread over the whole circle, density that doesn't depend on brush size, and constant density, which tops
/// painted ground up instead of stacking more on it.
/// </summary>
[TestClass]
public class ClutterSprayTests
{
	/// <summary>
	/// One jittered point per <paramref name="spacing"/> square over <paramref name="bounds"/>, as the scatterers offer them.
	/// </summary>
	static List<ClutterInstance> Jittered( BBox bounds, float spacing, int seed, float z = 0f )
	{
		var random = new Random( seed );
		var list = new List<ClutterInstance>();
		for ( var y = bounds.Mins.y; y < bounds.Maxs.y - 1e-3f; y += spacing )
			for ( var x = bounds.Mins.x; x < bounds.Maxs.x - 1e-3f; x += spacing )
				list.Add( new ClutterInstance { Transform = new Transform( new Vector3( x + random.NextSingle() * spacing, y + random.NextSingle() * spacing, z ) ) } );
		return list;
	}

	static BBox Square( Vector3 center, float radius ) => BBox.FromPositionAndSize( center, radius * 2f );

	static float Flat( ClutterInstance i, Vector3 c ) => new Vector2( i.Transform.Position.x - c.x, i.Transform.Position.y - c.y ).Length;

	[TestMethod]
	public void FalloffWeightIsFlatInsideThenEasesToTheEdge()
	{
		Assert.AreEqual( 1f, ClutterSpray.FalloffWeight( 99.9f, 100f, 0f ) );
		Assert.AreEqual( 1f, ClutterSpray.FalloffWeight( 100f, 100f, 0f ) );
		Assert.AreEqual( 0f, ClutterSpray.FalloffWeight( 100.1f, 100f, 0f ) );

		// Falloff 0.5: flat to 50, half at 75, nothing at 100.
		Assert.AreEqual( 1f, ClutterSpray.FalloffWeight( 50f, 100f, 0.5f ) );
		Assert.AreEqual( 0.5f, ClutterSpray.FalloffWeight( 75f, 100f, 0.5f ), 1e-4f );
		Assert.AreEqual( 0f, ClutterSpray.FalloffWeight( 100f, 100f, 0.5f ), 1e-6f );

		// Falloff 1 eases from the centre, and never rises.
		Assert.AreEqual( 1f, ClutterSpray.FalloffWeight( 0f, 100f, 1f ) );
		var last = 1f;
		for ( var d = 0f; d <= 100f; d += 5f )
		{
			var w = ClutterSpray.FalloffWeight( d, 100f, 1f );
			Assert.IsTrue( w <= last + 1e-6f, $"weight rose at {d}" );
			last = w;
		}

		Assert.AreEqual( 0f, ClutterSpray.FalloffWeight( 0f, 0f, 0f ) );
	}

	[TestMethod]
	public void HardEdgeKeepsEverythingInTheCircleAndNothingOutside()
	{
		var center = new Vector3( 300, -200, 50 );
		var bounds = Square( center, 100f );
		var scattered = Jittered( bounds, 5f, 1, center.z );
		var kept = new List<ClutterInstance>();

		var n = ClutterSpray.Select( scattered, bounds, new ClutterStamp( center, 100f, 1f, 0f, false ), null, new Random( 2 ), kept );

		var inside = scattered.Count( x => Flat( x, center ) <= 100f );
		Assert.AreEqual( inside, n );
		Assert.AreEqual( n, kept.Count );
		Assert.IsTrue( kept.All( x => Flat( x, center ) <= 100f ) );
		Assert.IsTrue( n < scattered.Count );
	}

	[TestMethod]
	public void FalloffThinsTheEdgeAndKeepsTheMiddle()
	{
		var center = Vector3.Zero;
		var bounds = Square( center, 200f );
		var scattered = Jittered( bounds, 4f, 3 );
		var kept = new List<ClutterInstance>();

		ClutterSpray.Select( scattered, bounds, new ClutterStamp( center, 200f, 1f, 1f, false ), null, new Random( 4 ), kept );

		float Share( float from, float to ) =>
			kept.Count( x => Flat( x, center ) is var d && d >= from && d < to ) / (float)scattered.Count( x => Flat( x, center ) is var d && d >= from && d < to );

		var middle = Share( 0f, 40f );
		var halfway = Share( 90f, 110f );
		var edge = Share( 170f, 200f );
		Assert.IsTrue( middle > 0.9f, $"middle {middle}" );
		Assert.IsTrue( halfway > 0.35f && halfway < 0.65f, $"halfway {halfway}" );
		Assert.IsTrue( edge < 0.1f, $"edge {edge}" );
	}

	/// <summary>
	/// Opacity keeps that share of the circle, spread over all of it: the scatterer's points come row by row, and the old
	/// brush took the first ones, filling the near half of the circle and leaving the far half bare.
	/// </summary>
	[TestMethod]
	public void OpacityKeepsItsShareEvenlyOverTheCircle()
	{
		var center = Vector3.Zero;
		var bounds = Square( center, 200f );
		var scattered = Jittered( bounds, 4f, 5 );
		var kept = new List<ClutterInstance>();

		ClutterSpray.Select( scattered, bounds, new ClutterStamp( center, 200f, 0.5f, 0f, false ), null, new Random( 6 ), kept );

		var inside = scattered.Count( x => Flat( x, center ) <= 200f );
		var share = kept.Count / (float)inside;
		Assert.IsTrue( share > 0.45f && share < 0.55f, $"kept {share} of the circle" );

		var near = kept.Count( x => x.Transform.Position.y < 0 );
		var far = kept.Count - near;
		Assert.IsTrue( MathF.Abs( near - far ) < 0.1f * kept.Count, $"near half {near}, far half {far}" );
	}

	[TestMethod]
	public void DensityDoesNotDependOnBrushSize()
	{
		static float PerArea( float radius )
		{
			var bounds = Square( Vector3.Zero, radius );
			var kept = new List<ClutterInstance>();
			ClutterSpray.Select( Jittered( bounds, 8f, 7 ), bounds, new ClutterStamp( Vector3.Zero, radius, 0.7f, 0f, true ), null, new Random( 8 ), kept );
			return kept.Count / (MathF.PI * radius * radius);
		}

		var small = PerArea( 96f );
		var large = PerArea( 768f );
		Assert.AreEqual( 1f, small / large, 0.12f, $"small {small}, large {large}" );
	}

	/// <summary>
	/// Six stamps on one spot, each with fresh scatter: with constant density the first fills it and the rest add almost
	/// nothing; without it every stamp adds as many again.
	/// </summary>
	[TestMethod]
	[DataRow( 1f )]
	[DataRow( 0.4f )]
	public void ConstantDensityDoesNotStackRepeatedStamps( float opacity )
	{
		int Total( bool constant, out int first )
		{
			var center = new Vector3( 10, 20, 0 );
			var bounds = Square( center, 150f );
			var painted = new List<Vector3>();
			first = 0;
			for ( int pass = 0; pass < 6; pass++ )
			{
				var kept = new List<ClutterInstance>();
				ClutterSpray.Select( Jittered( bounds, 6f, 100 + pass ), bounds, new ClutterStamp( center, 150f, opacity, 0f, constant ), painted, new Random( 200 + pass ), kept );
				painted.AddRange( kept.Select( x => x.Transform.Position ) );
				if ( pass == 0 ) first = kept.Count;
			}
			return painted.Count;
		}

		var stacked = Total( false, out var firstStacked );
		var constant = Total( true, out var firstConstant );

		Assert.IsTrue( stacked > 5.5f * firstStacked, $"stacked {stacked} from {firstStacked}" );
		Assert.IsTrue( constant < 1.25f * firstConstant, $"constant {constant} from {firstConstant}" );
		Assert.AreEqual( firstStacked, firstConstant, 0.05f * firstStacked, "the first stamp on bare ground is the same" );
	}

	[TestMethod]
	public void ConstantDensityFillsOnlyTheGap()
	{
		var center = Vector3.Zero;
		var bounds = Square( center, 160f );

		// The left half is painted already.
		var painted = Jittered( bounds, 6f, 9 ).Where( x => x.Transform.Position.x < 0 && Flat( x, center ) <= 160f ).Select( x => x.Transform.Position ).ToList();

		var fresh = new List<ClutterInstance>();
		ClutterSpray.Select( Jittered( bounds, 6f, 10 ), bounds, new ClutterStamp( center, 160f, 1f, 0f, false ), null, new Random( 11 ), fresh );

		var kept = new List<ClutterInstance>();
		ClutterSpray.Select( Jittered( bounds, 6f, 10 ), bounds, new ClutterStamp( center, 160f, 1f, 0f, true ), painted, new Random( 11 ), kept );

		var share = kept.Count / (float)fresh.Count;
		Assert.IsTrue( share > 0.4f && share < 0.6f, $"kept {share} of a fresh stamp" );
		var right = kept.Count( x => x.Transform.Position.x > 0 ) / (float)kept.Count;
		Assert.IsTrue( right > 0.95f, $"{right} of the new ones are in the bare half" );
	}

	[TestMethod]
	public void ConstantDensityIgnoresClutterOnAnotherFloor()
	{
		var center = Vector3.Zero;
		var bounds = Square( center, 100f );
		var upstairs = Jittered( bounds, 5f, 12, 200f ).Select( x => x.Transform.Position ).ToList();

		var kept = new List<ClutterInstance>();
		var scattered = Jittered( bounds, 5f, 13 );
		var n = ClutterSpray.Select( scattered, bounds, new ClutterStamp( center, 100f, 1f, 0f, true ), upstairs, new Random( 14 ), kept );

		Assert.AreEqual( scattered.Count( x => Flat( x, center ) <= 100f ), n );
	}

	[TestMethod]
	public void SpacingIsTheSideOfEachKeptInstancesSquare()
	{
		var bounds = BBox.FromPositionAndSize( Vector3.Zero, new Vector3( 100, 100, 10 ) );
		Assert.AreEqual( 10f, ClutterSpray.Spacing( bounds, 100, 1f ), 1e-4f );
		Assert.AreEqual( 20f, ClutterSpray.Spacing( bounds, 100, 0.25f ), 1e-4f );
		Assert.AreEqual( 0f, ClutterSpray.Spacing( bounds, 0, 1f ) );
	}

	/// <summary>
	/// A stamp on a wall measures its circle across the wall: points on the wall's face within the radius of the centre
	/// (in y and z for a wall facing x) are kept, however far apart they are in x and y alone, and ones outside aren't.
	/// </summary>
	[TestMethod]
	public void WallStampMeasuresTheCircleAcrossTheWall()
	{
		var center = new Vector3( 600, 0, 100 );
		var scattered = new List<ClutterInstance>();
		for ( var z = -200f; z <= 400f; z += 10f )
			for ( var y = -200f; y <= 200f; y += 10f )
				scattered.Add( new ClutterInstance { Transform = new Transform( new Vector3( 600, y, z ) ) } );

		var stamp = new ClutterStamp( center, 100f, Normal: Vector3.Backward );
		var kept = new List<ClutterInstance>();
		ClutterSpray.Select( scattered, Square( center, 100f ), stamp, null, new Random( 1 ), kept );

		var inside = scattered.Count( x => new Vector2( x.Transform.Position.y, x.Transform.Position.z - 100f ).Length <= 100f );
		Assert.AreEqual( inside, kept.Count );
		Assert.IsTrue( kept.Any( x => x.Transform.Position.z > 190f ) && kept.Any( x => x.Transform.Position.z < 10f ) );

		// The same points with a floor stamp: only the column through the centre is within 100 in x and y.
		kept.Clear();
		ClutterSpray.Select( scattered, Square( center, 100f ), stamp with { Normal = Vector3.Up }, null, new Random( 1 ), kept );
		Assert.IsTrue( kept.All( x => MathF.Abs( x.Transform.Position.y ) <= 100f ) );
		Assert.AreEqual( scattered.Count( x => MathF.Abs( x.Transform.Position.y ) <= 100f ), kept.Count );
	}

	[TestMethod]
	public void BrushUpFollowsTheSurface()
	{
		Assert.AreEqual( Vector3.Up, ClutterSpray.BrushUp( default ) );
		Assert.AreEqual( Vector3.Up, ClutterSpray.BrushUp( new Vector3( 0.5f, 0, 1 ) ) );
		Assert.AreEqual( Vector3.Down, ClutterSpray.BrushUp( new Vector3( 0, 0.3f, -1 ) ) );
		Assert.AreEqual( Vector3.Left, ClutterSpray.BrushUp( Vector3.Left * 3 ) );
		Assert.AreEqual( Vector3.Up, new ClutterStamp( Vector3.Zero, 1f ).Up );
	}
}
