using Borealis.Source2.World;
using Sandbox;
using N3 = System.Numerics.Vector3;
using N4 = System.Numerics.Vector4;
using NMatrix = System.Numerics.Matrix4x4;

namespace BorealisTests;

/// <summary>
/// A compiled map's world aggregate fragments as Borealis places them (<see cref="MapGeometry.Instance.FragmentTransforms"/>):
/// each flagged fragment takes the next entry of the aggregate's transform table, the map's origin on top, and its tint
/// multiplies its draw call's.
/// </summary>
[TestClass]
public class MapAggregateFragmentTests
{
	static AggregateMesh Fragment( bool transformed, N4 tint = default ) => new( 0, tint == default ? N4.One : tint, N3.Zero, N3.One, 0, transformed );

	static void AreAt( Vector3 expected, Matrix3x4 transform, string message )
	{
		Assert.AreEqual( expected.x, transform.Row0.w, 1e-4f, message );
		Assert.AreEqual( expected.y, transform.Row1.w, 1e-4f, message );
		Assert.AreEqual( expected.z, transform.Row2.w, 1e-4f, message );
	}

	[TestMethod]
	public void FlaggedFragmentsTakeTheTableInOrderWithTheMapOrigin()
	{
		var origin = new Vector3( 100, 200, 300 );
		var scaled = NMatrix.CreateScale( 2 ) * NMatrix.CreateTranslation( 1, 2, 3 );
		var source = new WorldAggregate
		{
			// Sparse flags, the last flagged fragment past the end of a table one entry short
			Meshes = [Fragment( false ), Fragment( true ), Fragment( false ), Fragment( false ), Fragment( true ), Fragment( true )],
			FragmentTransforms = [scaled, NMatrix.CreateTranslation( -5, 0, 0 )],
		};

		var transforms = MapGeometry.Instance.FragmentTransforms( source, origin );
		Assert.AreEqual( 6, transforms.Length, "one per fragment" );
		AreAt( origin, transforms[0], "an unflagged fragment sits at the origin" );
		AreAt( origin + new Vector3( 1, 2, 3 ), transforms[1], "the first flagged takes the first entry" );
		Assert.AreEqual( 2, transforms[1].Row0.x, 1e-4f, "with its scale" );
		AreAt( origin, transforms[2], "unflagged ones between take none" );
		AreAt( origin, transforms[3], "unflagged ones between take none" );
		AreAt( origin + new Vector3( -5, 0, 0 ), transforms[4], "the next flagged takes the next entry" );
		Assert.AreEqual( 1, transforms[4].Row0.x, 1e-4f );
		AreAt( origin, transforms[5], "one past a short table sits at the origin" );
		Assert.AreEqual( 1, transforms[5].Row1.y, 1e-4f );

		// No table at all
		var bare = MapGeometry.Instance.FragmentTransforms( source with { FragmentTransforms = null }, origin );
		foreach ( var transform in bare ) AreAt( origin, transform, "no table: every fragment at the origin" );
	}

	[TestMethod]
	public void AFragmentsTintMultipliesItsDrawCalls()
	{
		var tint = MapGeometry.Instance.FragmentTint( new N3( 0.5f, 1, 0.25f ), new N4( 0.5f, 0.5f, 2, 1 ) );
		Assert.AreEqual( new Vector3( 0.25f, 0.5f, 0.5f ), tint );
	}
}
