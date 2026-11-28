using System;
using System.Collections.Generic;

namespace SceneTests.Components;

/// <summary>
/// SplineComponent: points in local space, open or closed, evaluated by distance, saved with the scene; and the
/// components that follow one: CableComponent builds its tube along it, VerletRope starts in its shape.
/// </summary>
[TestClass]
public class SplineComponentTest
{
	static Spline.Point Point( Vector3 position, Vector3 tangent = default, float scale = 1 ) => new()
	{
		Position = position,
		In = -tangent,
		Out = tangent,
		Mode = Spline.HandleMode.Split,
		Scale = scale,
	};

	static SplineComponent Line( GameObject go, params Vector3[] points )
	{
		var spline = go.Components.Create<SplineComponent>();
		foreach ( var p in points ) spline.Spline.AddPoint( Point( p ) );
		return spline;
	}

	static void TickUntil( Scene scene, Func<bool> condition, string because )
	{
		var timer = System.Diagnostics.Stopwatch.StartNew();
		while ( !condition() && timer.ElapsedMilliseconds < 4000 ) scene.GameTick();
		Assert.IsTrue( condition(), because );
	}

	/// <summary>
	/// The shortest distance from a point to a polyline.
	/// </summary>
	static float DistanceTo( IReadOnlyList<Vector3> line, Vector3 point )
	{
		float best = float.MaxValue;
		for ( int i = 1; i < line.Count; i++ )
		{
			var a = line[i - 1];
			var ab = line[i] - a;
			float t = ab.LengthSquared > 0 ? Math.Clamp( (point - a).Dot( ab ) / ab.LengthSquared, 0, 1 ) : 0;
			best = MathF.Min( best, point.Distance( a + ab * t ) );
		}
		return best;
	}

	/// <summary>
	/// A straight two-segment spline is as long as its legs; samples by distance land along it, clamped at the ends;
	/// world samples follow the GameObject; the closest distance to a world point is its projection.
	/// </summary>
	[TestMethod]
	public void EvaluatesByDistance()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 0, 0, 50 );
		var spline = Line( go, new Vector3( 0, 0, 0 ), new Vector3( 100, 0, 0 ), new Vector3( 100, 100, 0 ) );

		Assert.AreEqual( 3, spline.PointCount );
		Assert.AreEqual( 200f, spline.Length, 0.5f );
		Assert.IsTrue( spline.SampleAtDistance( 50 ).Position.AlmostEqual( new Vector3( 50, 0, 0 ), 0.5f ), $"{spline.SampleAtDistance( 50 ).Position}" );
		Assert.IsTrue( spline.SampleAtDistance( 150 ).Position.AlmostEqual( new Vector3( 100, 50, 0 ), 0.5f ), $"{spline.SampleAtDistance( 150 ).Position}" );
		Assert.IsTrue( spline.SampleAtDistance( -10 ).Position.AlmostEqual( Vector3.Zero, 0.01f ) );
		Assert.IsTrue( spline.SampleAtDistance( 1000 ).Position.AlmostEqual( new Vector3( 100, 100, 0 ), 0.01f ) );
		Assert.IsTrue( spline.GetWorldPositionAtDistance( 50 ).AlmostEqual( new Vector3( 50, 0, 50 ), 0.5f ) );
		Assert.IsTrue( spline.GetWorldTransformAtDistance( 50 ).Forward.AlmostEqual( Vector3.Forward, 0.01f ), "faces along the tangent" );
		Assert.AreEqual( 30f, spline.GetDistanceClosestTo( new Vector3( 30, -20, 50 ) ), 0.5f );
	}

	/// <summary>
	/// Closing adds the segment back to the first point (the closing point isn't counted); every edit bumps the version
	/// and raises Changed; a single point can't close.
	/// </summary>
	[TestMethod]
	public void ClosesAndCountsEdits()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var spline = scene.CreateObject().Components.Create<SplineComponent>();
		spline.Spline.AddPoint( Point( Vector3.Zero ) );
		spline.IsLoop = true;
		Assert.IsFalse( spline.IsLoop, "one point can't close" );

		spline.Spline.AddPoint( Point( new Vector3( 100, 0, 0 ) ) );
		spline.Spline.AddPoint( Point( new Vector3( 100, 100, 0 ) ) );
		int changes = 0;
		spline.Changed += () => changes++;
		var version = spline.Version;

		spline.IsLoop = true;
		Assert.IsTrue( spline.IsLoop );
		Assert.AreEqual( 3, spline.PointCount );
		Assert.AreEqual( 100 + 100 + 100 * MathF.Sqrt( 2 ), spline.Length, 1f );
		Assert.IsTrue( spline.Version > version );
		Assert.IsTrue( changes > 0 );

		spline.Spline.InsertPoint( 1, Point( new Vector3( 50, -10, 0 ) ) );
		spline.Spline.RemovePoint( 1 );
		Assert.IsTrue( changes >= 3, $"{changes}" );

		spline.IsLoop = false;
		Assert.AreEqual( 200f, spline.Length, 1f );
	}

	/// <summary>
	/// The points (with tangents, roll and scale) and the loop survive saving and loading.
	/// </summary>
	[TestMethod]
	public void SavesAndLoads()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var spline = go.Components.Create<SplineComponent>();
		spline.Spline.AddPoint( Point( Vector3.Zero, new Vector3( 20, 0, 10 ), 2 ) );
		spline.Spline.AddPoint( Point( new Vector3( 100, 0, 0 ), new Vector3( 0, 30, 0 ) ) );
		spline.Spline.AddPoint( Point( new Vector3( 100, 100, 0 ) ) );
		spline.IsLoop = true;
		var length = spline.Length;

		var json = go.Serialize();
		go.Destroy();
		scene.ProcessDeletes();
		SceneUtility.MakeIdGuidsUnique( json );
		var clone = new GameObject( false );
		clone.Deserialize( json );
		clone.Enabled = true;

		var loaded = clone.Components.Get<SplineComponent>();
		Assert.IsNotNull( loaded );
		Assert.IsTrue( loaded.IsLoop );
		Assert.AreEqual( 3, loaded.PointCount );
		Assert.AreEqual( length, loaded.Length, 0.01f );
		var first = loaded.Spline.GetPoint( 0 );
		Assert.IsTrue( first.Out.AlmostEqual( new Vector3( 20, 0, 10 ) ) );
		Assert.AreEqual( Spline.HandleMode.Split, first.Mode );
		Assert.IsTrue( first.Scale.AlmostEqual( new Vector3( 2 ) ) );

		// Edits to the loaded spline are still seen.
		var version = loaded.Version;
		loaded.Spline.AddPoint( Point( new Vector3( 0, 200, 0 ) ) );
		Assert.IsTrue( loaded.Version > version );
	}

	/// <summary>
	/// A cable following a spline puts its rings on the curve at its radius: per segment, at least four rings, or one
	/// per spacing; a point's scale widens it there. Editing the spline rebuilds it, and so does moving the spline when
	/// it's on another GameObject.
	/// </summary>
	[TestMethod]
	public void CableFollowsSpline()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var spline = go.Components.Create<SplineComponent>();
		spline.Spline.AddPoint( Point( Vector3.Zero, new Vector3( 30, 0, 30 ) ) );
		spline.Spline.AddPoint( Point( new Vector3( 200, 0, 0 ), new Vector3( 30, 0, -30 ) ) );
		spline.Spline.AddPoint( Point( new Vector3( 220, 0, 0 ), default, 2 ) );
		var cable = go.Components.Create<CableComponent>();
		cable.Spline = spline;
		cable.SplineSpacing = 10;
		cable.Subdivisions = 6;
		cable.CapEnds = false;
		cable.Rebuild();

		var mesh = go.Components.Get<MeshComponent>().Mesh;
		Assert.IsNotNull( mesh );
		int rings = Math.Max( 4, (int)MathF.Ceiling( spline.Spline.GetSegmentLength( 0 ) / 10 ) ) + 4 - 1;
		Assert.AreEqual( rings * 6, mesh.VertexHandles.Count(), "rings x sides" );

		var curve = spline.GetPolyline();
		foreach ( var v in mesh.VertexHandles )
		{
			var position = mesh.GetVertexPosition( v );
			float radius = position.x > 199 ? 16 : 8;
			Assert.IsTrue( position.x > 199 || MathF.Abs( DistanceTo( curve, position ) - 8 ) < 0.6f, $"{position} is {DistanceTo( curve, position )} from the curve" );
			Assert.IsTrue( DistanceTo( curve, position ) < radius + 0.6f, $"{position}" );
		}

		// An edit rebuilds.
		var before = mesh;
		spline.Spline.UpdatePoint( 1, Point( new Vector3( 200, 0, 100 ) ) );
		TickUntil( scene, () => go.Components.Get<MeshComponent>().Mesh != before && go.Components.Get<MeshComponent>().Mesh.CalculateBounds().Maxs.z > 100, "an edit to the spline rebuilds the cable" );

		// A spline elsewhere: the cable is built in its own space, and moving the spline moves it.
		var other = scene.CreateObject();
		other.WorldPosition = new Vector3( 0, 500, 0 );
		var remote = Line( other, Vector3.Zero, new Vector3( 100, 0, 0 ) );
		cable.Spline = remote;
		cable.Rebuild();
		var bounds = go.Components.Get<MeshComponent>().Mesh.CalculateBounds();
		Assert.AreEqual( 500f, bounds.Center.y, 0.5f );
		before = go.Components.Get<MeshComponent>().Mesh;
		other.WorldPosition = new Vector3( 0, 600, 0 );
		TickUntil( scene, () => go.Components.Get<MeshComponent>().Mesh is { } m && m != before && MathF.Abs( m.CalculateBounds().Center.y - 600 ) < 0.5f, "moving the spline moves the cable" );
	}

	/// <summary>
	/// A closed spline gives a closed cable without end caps.
	/// </summary>
	[TestMethod]
	public void ClosedSplineMakesClosedCable()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var spline = Line( go, Vector3.Zero, new Vector3( 100, 0, 0 ), new Vector3( 100, 100, 0 ), new Vector3( 0, 100, 0 ) );
		spline.IsLoop = true;
		var cable = go.Components.Create<CableComponent>();
		cable.Spline = spline;
		cable.Subdivisions = 4;
		cable.SplineSpacing = 1000;
		cable.Rebuild();

		var mesh = go.Components.Get<MeshComponent>().Mesh;
		// Four segments, four rings each, shared ends: 13 rings; quads only, no caps.
		Assert.AreEqual( 13 * 4, mesh.VertexHandles.Count() );
		Assert.AreEqual( 12 * 4, mesh.FaceHandles.Count() );
	}

	/// <summary>
	/// A rope following a spline starts on it, its ends held at the spline's ends, and hangs from them.
	/// </summary>
	[TestMethod]
	public void RopeFollowsSpline()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var splineGo = scene.CreateObject();
		splineGo.WorldPosition = new Vector3( 0, 0, 100 );
		var spline = Line( splineGo, Vector3.Zero, new Vector3( 50, 0, 40 ), new Vector3( 100, 0, 0 ) );

		var ropeGo = scene.CreateObject();
		var line = ropeGo.Components.Create<LineRenderer>();
		var rope = ropeGo.Components.Create<VerletRope>( false );
		rope.SegmentCount = 8;
		rope.Spline = spline;
		rope.Enabled = true;

		for ( int i = 0; i < 20; i++ ) scene.GameTick();

		Assert.AreEqual( 9, line.VectorPoints.Count );
		Assert.IsTrue( line.VectorPoints[0].AlmostEqual( new Vector3( 0, 0, 100 ), 0.5f ), $"{line.VectorPoints[0]}" );
		Assert.IsTrue( line.VectorPoints[^1].AlmostEqual( new Vector3( 100, 0, 100 ), 0.5f ), $"{line.VectorPoints[^1]}" );
		var minZ = line.VectorPoints.Min( p => p.z );
		Assert.IsTrue( minZ < 99f && minZ > 0, $"as long as the spline, the rope hangs below its ends: {minZ}" );

		// With a free end it hangs from the start only.
		rope.FreeEnd = true;
		for ( int i = 0; i < 40; i++ ) scene.GameTick();
		Assert.IsTrue( line.VectorPoints[0].AlmostEqual( new Vector3( 0, 0, 100 ), 0.5f ) );
		Assert.IsTrue( line.VectorPoints[^1].z < 90, $"the free end falls: {line.VectorPoints[^1]}" );
	}
}
