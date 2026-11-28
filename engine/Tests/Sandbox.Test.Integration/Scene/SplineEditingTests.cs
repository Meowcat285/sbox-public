using System;
using Editor;

namespace SceneTests;

/// <summary>
/// The Spline tool's edits (<see cref="SplineEditing"/>): create, add at either end, insert on the curve keeping its
/// shape, move points and handles, delete, pick under a ray; closed splines stay closed.
/// </summary>
[TestClass]
public class SplineEditingTests
{
	static float Radius( Vector3 _ ) => 2;

	/// <summary>
	/// A spline is made at a world position with one point there; points added at the end and the start land at the
	/// world positions given, whatever the GameObject's transform.
	/// </summary>
	[TestMethod]
	public void CreatesAndAppends()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var spline = SplineEditing.Create( scene, new Vector3( 100, 0, 0 ) );
		Assert.AreEqual( 1, spline.PointCount );
		Assert.IsTrue( spline.GameObject.WorldPosition.AlmostEqual( new Vector3( 100, 0, 0 ) ) );
		spline.GameObject.WorldRotation = Rotation.FromYaw( 90 );

		Assert.AreEqual( 1, SplineEditing.Append( spline, new Vector3( 200, 0, 0 ) ) );
		Assert.AreEqual( 0, SplineEditing.Append( spline, new Vector3( 0, 0, 0 ), atStart: true ) );
		Assert.AreEqual( 3, spline.PointCount );
		Assert.IsTrue( spline.GetWorldPositionAtDistance( 0 ).AlmostEqual( Vector3.Zero, 0.01f ) );
		Assert.IsTrue( spline.GetWorldPositionAtDistance( spline.Length ).AlmostEqual( new Vector3( 200, 0, 0 ), 0.01f ) );
		Assert.AreEqual( 200f, spline.Length, 0.5f );
	}

	/// <summary>
	/// Inserting on a curved segment adds a point there and leaves the curve where it was; deleting a point removes it.
	/// </summary>
	[TestMethod]
	public void InsertsKeepingShapeAndDeletes()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var spline = SplineEditing.Create( scene, Vector3.Zero );
		SplineEditing.Append( spline, new Vector3( 100, 100, 0 ) );
		SplineEditing.Append( spline, new Vector3( 200, 0, 50 ) );
		var before = Enumerable.Range( 0, 21 ).Select( i => spline.GetWorldPositionAtDistance( spline.Length * i / 20 ) ).ToArray();
		var length = spline.Length;

		int index = SplineEditing.Insert( spline, length * 0.3f );
		Assert.AreEqual( 1, index );
		Assert.AreEqual( 4, spline.PointCount );
		Assert.AreEqual( length, spline.Length, length * 0.002f );
		Assert.IsTrue( spline.GetWorldPositionAtDistance( spline.GetDistanceClosestTo( spline.GetWorldPositionAtDistance( length * 0.3f ) ) )
			.AlmostEqual( spline.WorldTransform.PointToWorld( spline.Spline.GetPoint( 1 ).Position ), 1f ) );
		foreach ( var p in before )
			Assert.IsTrue( p.Distance( spline.GetWorldPositionAtDistance( spline.GetDistanceClosestTo( p ) ) ) < 0.5f, $"{p} moved off the curve" );

		SplineEditing.Delete( spline, index );
		Assert.AreEqual( 3, spline.PointCount );
	}

	/// <summary>
	/// Moving a point puts it at the world position; dragging an automatic point's handle makes it mirrored (the other
	/// handle opposite), a split point keeps its other handle.
	/// </summary>
	[TestMethod]
	public void MovesPointsAndHandles()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var spline = SplineEditing.Create( scene, new Vector3( 0, 0, 10 ) );
		SplineEditing.Append( spline, new Vector3( 100, 0, 10 ) );
		SplineEditing.Append( spline, new Vector3( 200, 0, 10 ) );

		SplineEditing.Move( spline, 1, new Vector3( 100, 50, 10 ) );
		Assert.IsTrue( spline.WorldTransform.PointToWorld( spline.Spline.GetPoint( 1 ).Position ).AlmostEqual( new Vector3( 100, 50, 10 ) ) );

		SplineEditing.MoveHandle( spline, 1, true, new Vector3( 130, 50, 10 ) );
		var point = spline.Spline.GetPoint( 1 );
		Assert.AreEqual( Spline.HandleMode.Mirrored, point.Mode );
		Assert.IsTrue( point.Out.AlmostEqual( new Vector3( 30, 0, 0 ), 0.01f ), $"{point.Out}" );
		Assert.IsTrue( point.In.AlmostEqual( new Vector3( -30, 0, 0 ), 0.01f ), $"{point.In}" );

		SplineEditing.SetMode( spline, 1, Spline.HandleMode.Split );
		SplineEditing.MoveHandle( spline, 1, false, new Vector3( 100, 80, 10 ) );
		point = spline.Spline.GetPoint( 1 );
		Assert.IsTrue( point.In.AlmostEqual( new Vector3( 0, 30, 0 ), 0.01f ), $"{point.In}" );
		Assert.IsTrue( point.Out.AlmostEqual( new Vector3( 30, 0, 0 ), 0.01f ), "a split point keeps its other handle" );

		SplineEditing.SetRollAndScale( spline, 1, 45, new Vector3( 2 ) );
		Assert.AreEqual( 45f, spline.Spline.GetPoint( 1 ).Roll );
	}

	/// <summary>
	/// A closed spline stays closed when its first point moves, when points are added and inserted (including on the
	/// closing segment, its shape kept) and deleted, and opens when fewer than three points are left.
	/// </summary>
	[TestMethod]
	public void ClosedSplinesStayClosed()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var spline = SplineEditing.Create( scene, Vector3.Zero );
		SplineEditing.Append( spline, new Vector3( 100, 0, 0 ) );
		SplineEditing.Append( spline, new Vector3( 100, 100, 0 ) );
		SplineEditing.Append( spline, new Vector3( 0, 100, 0 ) );
		spline.IsLoop = true;

		SplineEditing.Move( spline, 0, new Vector3( -20, -20, 0 ) );
		Assert.IsTrue( spline.IsLoop, "moving the first point keeps it closed" );
		Assert.AreEqual( 4, spline.PointCount );

		SplineEditing.Append( spline, new Vector3( -50, 50, 0 ) );
		Assert.IsTrue( spline.IsLoop );
		Assert.AreEqual( 5, spline.PointCount );

		// Split mode handles on the closing segment, then insert on it.
		for ( int i = 0; i < spline.PointCount; i++ ) SplineEditing.SetMode( spline, i, Spline.HandleMode.Split );
		var closingStart = spline.Spline.GetDistanceAtPoint( spline.PointCount - 1 );
		var before = Enumerable.Range( 0, 11 ).Select( i => spline.GetWorldPositionAtDistance( closingStart + (spline.Length - closingStart) * i / 10 ) ).ToArray();
		int index = SplineEditing.Insert( spline, (closingStart + spline.Length) * 0.5f );
		Assert.AreEqual( 5, index );
		Assert.IsTrue( spline.IsLoop );
		foreach ( var p in before )
			Assert.IsTrue( p.Distance( spline.GetWorldPositionAtDistance( spline.GetDistanceClosestTo( p ) ) ) < 0.5f, $"{p} moved off the closing segment" );
		// A later edit reopens and recloses it: the closing segment keeps its shape through that too.
		SplineEditing.Move( spline, 2, spline.WorldTransform.PointToWorld( spline.Spline.GetPoint( 2 ).Position ) + Vector3.Up );
		foreach ( var p in before )
			Assert.IsTrue( p.Distance( spline.GetWorldPositionAtDistance( spline.GetDistanceClosestTo( p ) ) ) < 0.5f, $"{p} moved off the closing segment after an edit" );

		while ( spline.PointCount > 3 ) SplineEditing.Delete( spline, 0 );
		Assert.IsTrue( spline.IsLoop );
		SplineEditing.Delete( spline, 0 );
		Assert.IsFalse( spline.IsLoop, "two points can't stay closed" );
		Assert.AreEqual( 2, spline.PointCount );
	}

	/// <summary>
	/// A ray through a point picks it; a ray through the curve between points picks the distance there; a ray past
	/// both picks nothing.
	/// </summary>
	[TestMethod]
	public void PicksPointsAndCurve()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var spline = SplineEditing.Create( scene, new Vector3( 0, 0, 0 ) );
		SplineEditing.Append( spline, new Vector3( 100, 0, 0 ) );
		SplineEditing.Append( spline, new Vector3( 200, 0, 0 ) );

		var down = new Ray( new Vector3( 100, 0, 500 ), Vector3.Down );
		Assert.AreEqual( 1, SplineEditing.PickPoint( spline, down, Radius ) );
		Assert.AreEqual( -1, SplineEditing.PickPoint( spline, new Ray( new Vector3( 50, 0, 500 ), Vector3.Down ), Radius ) );

		Assert.IsTrue( SplineEditing.PickCurve( spline, new Ray( new Vector3( 50, 1, 500 ), Vector3.Down ), Radius, out var distance ) );
		Assert.AreEqual( 50f, distance, 1f );
		Assert.IsFalse( SplineEditing.PickCurve( spline, new Ray( new Vector3( 50, 30, 500 ), Vector3.Down ), Radius, out _ ) );
	}
}
