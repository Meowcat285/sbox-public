using Editor.MeshEditor;
using HalfEdgeMesh;
using SceneTests;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests;

/// <summary>
/// The Displacement tool's sculpt modes and falloff curves (<see cref="DisplacementEditing"/>, <see cref="SculptStroke"/>),
/// on flat grids and a box: each mode moves the vertices under the brush the way its name says, leaves the rest alone,
/// and reverses with Invert where it has a reverse.
/// </summary>
[TestClass]
[DoNotParallelize]
public class DisplacementEditingTests : SceneTest
{
	const float Spacing = 8f;
	const int Cells = 10;
	static readonly Vector3 Center = new( Cells * Spacing / 2, Cells * Spacing / 2, 0 );

	/// <summary>A flat grid of <see cref="Cells"/> x <see cref="Cells"/> quads, <see cref="Spacing"/> apart, facing up.</summary>
	static PolygonMesh Grid( out VertexHandle[,] verts )
	{
		var mesh = new PolygonMesh();
		verts = new VertexHandle[Cells + 1, Cells + 1];
		for ( int y = 0; y <= Cells; y++ )
			for ( int x = 0; x <= Cells; x++ )
				verts[x, y] = mesh.AddVertices( new Vector3( x * Spacing, y * Spacing, 0 ) )[0];
		for ( int y = 0; y < Cells; y++ )
			for ( int x = 0; x < Cells; x++ )
				Assert.IsTrue( mesh.AddFace( verts[x, y], verts[x + 1, y], verts[x + 1, y + 1], verts[x, y + 1] ).IsValid );

		var face = mesh.FaceHandles.First();
		mesh.ComputeFaceNormal( face, out var n );
		Assert.IsTrue( n.AlmostEqual( Vector3.Up, 1e-4f ), $"grid faces up, got {n}" );
		return mesh;
	}

	static Dictionary<int, Vector3> Positions( PolygonMesh mesh ) => mesh.VertexHandles.ToDictionary( v => v.Index, mesh.GetVertexPosition );

	static SculptStroke Stroke( PolygonMesh mesh, Vector3 at, IReadOnlyDictionary<int, Vector3> basePositions = null )
	{
		var stroke = new SculptStroke();
		stroke.Begin( mesh, at, Vector3.Up, basePositions );
		return stroke;
	}

	static SculptBrush Brush( SculptMode mode, float radius = 30f, float strength = 0.5f, float hardness = 0f, SculptFalloff falloff = SculptFalloff.Linear )
		=> new() { Mode = mode, Radius = radius, Strength = strength, Hardness = hardness, Falloff = falloff };

	[TestMethod]
	public void FalloffCurvesRunFromCenterToEdge()
	{
		foreach ( var curve in Enum.GetValues<SculptFalloff>() )
		{
			Assert.AreEqual( 1f, DisplacementEditing.Weight( curve, 0f, 0f ), 1e-5f, $"{curve} center" );
			Assert.AreEqual( 0f, DisplacementEditing.Weight( curve, 0f, 1.01f ), 1e-5f, $"{curve} outside" );
			if ( curve != SculptFalloff.Constant )
				Assert.AreEqual( 0f, DisplacementEditing.Weight( curve, 0f, 1f ), 1e-5f, $"{curve} edge" );

			var last = 1f;
			for ( float t = 0; t <= 1f; t += 0.05f )
			{
				var w = DisplacementEditing.Weight( curve, 0.3f, t );
				Assert.IsTrue( w <= last + 1e-5f, $"{curve} rises at {t}" );
				if ( t <= 0.3f ) Assert.AreEqual( 1f, w, 1e-5f, $"{curve} inside hardness at {t}" );
				last = w;
			}

			Assert.AreEqual( 1f, DisplacementEditing.Weight( curve, 1f, 0.99f ), 1e-5f, $"{curve} hardness 1 is full weight" );
		}

		Assert.AreEqual( 0.5f, DisplacementEditing.Weight( SculptFalloff.Linear, 0f, 0.5f ), 1e-5f );
		Assert.AreEqual( 0.5f, DisplacementEditing.Weight( SculptFalloff.Smooth, 0f, 0.5f ), 1e-5f );
		Assert.AreEqual( MathF.Sqrt( 0.75f ), DisplacementEditing.Weight( SculptFalloff.Spherical, 0f, 0.5f ), 1e-5f );
		Assert.AreEqual( 0.25f, DisplacementEditing.Weight( SculptFalloff.Sharp, 0f, 0.5f ), 1e-5f );
		Assert.AreEqual( 1f, DisplacementEditing.Weight( SculptFalloff.Constant, 0f, 0.5f ), 1e-5f );
		Assert.IsTrue( DisplacementEditing.Weight( SculptFalloff.Smooth, 0f, 0.1f ) > DisplacementEditing.Weight( SculptFalloff.Linear, 0f, 0.1f ) );
		Assert.IsTrue( DisplacementEditing.Weight( SculptFalloff.Smooth, 0f, 0.9f ) < DisplacementEditing.Weight( SculptFalloff.Linear, 0f, 0.9f ) );
	}

	[TestMethod]
	public void FalloffImageIsTheCurveAroundItsCenter()
	{
		const int size = 64;
		var image = DisplacementEditing.WeightImage( SculptFalloff.Smooth, 0f, size );
		Assert.AreEqual( size * size, image.Length );
		Assert.IsTrue( image[size / 2 + size / 2 * size] > 0.99f, "center" );
		Assert.AreEqual( 0f, image[0], "corner" );
		for ( int y = 0; y < size; y++ )
			for ( int x = 0; x < size; x++ )
			{
				Assert.AreEqual( image[x + y * size], image[size - 1 - x + y * size], 1e-5f, "mirrored in x" );
				Assert.AreEqual( image[x + y * size], image[y + x * size], 1e-5f, "mirrored across the diagonal" );
			}
	}

	[TestMethod]
	public void RaiseAndLowerMoveAlongTheNormalByTheFalloff()
	{
		var mesh = Grid( out var verts );
		var before = Positions( mesh );
		var brush = Brush( SculptMode.Raise );
		var moved = Stroke( mesh, Center ).Dab( brush, Center, Vector3.Up );

		Assert.IsTrue( moved > 0 );
		foreach ( var v in mesh.VertexHandles )
		{
			var p0 = before[v.Index];
			var p = mesh.GetVertexPosition( v );
			var w = DisplacementEditing.Weight( SculptFalloff.Linear, 0f, p0.Distance( Center ) / brush.Radius );
			Assert.AreEqual( p0.x, p.x, 1e-4f );
			Assert.AreEqual( p0.y, p.y, 1e-4f );
			Assert.AreEqual( DisplacementEditing.Amplitude * brush.Strength * w, p.z, 1e-3f, $"vertex at {p0}" );
		}

		var c = verts[Cells / 2, Cells / 2];
		Assert.AreEqual( 8f, mesh.GetVertexPosition( c ).z, 1e-3f );

		var raised = Positions( mesh );

		var lowered = Grid( out _ );
		Stroke( lowered, Center ).Dab( Brush( SculptMode.Lower ), Center, Vector3.Up );
		foreach ( var v in lowered.VertexHandles )
			Assert.AreEqual( -raised[v.Index].z, lowered.GetVertexPosition( v ).z, 1e-3f, "lower mirrors raise" );

		var inverted = Brush( SculptMode.Raise );
		inverted.Invert = true;
		var invertedMesh = Grid( out _ );
		Stroke( invertedMesh, Center ).Dab( inverted, Center, Vector3.Up );
		foreach ( var v in invertedMesh.VertexHandles )
			Assert.AreEqual( -raised[v.Index].z, invertedMesh.GetVertexPosition( v ).z, 1e-3f, "inverted raise lowers" );
	}

	[TestMethod]
	public void VerticesOutsideTheBrushOrTheAllowedSetStay()
	{
		var mesh = Grid( out var verts );
		var allowed = new HashSet<int> { verts[Cells / 2, Cells / 2].Index };
		var moved = Stroke( mesh, Center ).Dab( Brush( SculptMode.Raise ), Center, Vector3.Up, allowed: allowed );
		Assert.AreEqual( 1, moved );
		foreach ( var v in mesh.VertexHandles )
			Assert.AreEqual( allowed.Contains( v.Index ) ? 8f : 0f, mesh.GetVertexPosition( v ).z, 1e-3f );

		mesh = Grid( out _ );
		Stroke( mesh, Center ).Dab( Brush( SculptMode.Raise, radius: 20f ), Center, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
		{
			var p = mesh.GetVertexPosition( v );
			if ( p.WithZ( 0 ).Distance( Center ) >= 20f ) Assert.AreEqual( 0f, p.z, 1e-5f, $"{p} is outside" );
		}
	}

	[TestMethod]
	public void FlattenMovesOntoTheStrokePlane()
	{
		var mesh = Grid( out var verts );
		var stroke = Stroke( mesh, Center );
		stroke.Dab( Brush( SculptMode.Raise, radius: 20f ), Center + Vector3.Left * 10, Vector3.Up );
		stroke.Dab( Brush( SculptMode.Lower, radius: 20f ), Center + Vector3.Right * 10, Vector3.Up );

		var raiseOnly = Brush( SculptMode.Flatten, radius: 100f, strength: 1f, hardness: 1f );
		raiseOnly.FlattenMode = SculptFlattenMode.RaiseOnly;
		var mixed = Positions( mesh );
		Stroke( mesh, Center ).Dab( raiseOnly, Center, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
			Assert.AreEqual( MathF.Max( mixed[v.Index].z, 0f ), mesh.GetVertexPosition( v ).z, 1e-3f, "raise only lifts what's below" );

		Stroke( mesh, Center ).Dab( Brush( SculptMode.Flatten, radius: 100f, strength: 1f, hardness: 1f ), Center, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
			Assert.AreEqual( 0f, mesh.GetVertexPosition( v ).z, 1e-3f, "flat on the plane" );
	}

	[TestMethod]
	public void SmoothLowersASpikeAndKeepsTheBorder()
	{
		var mesh = Grid( out var verts );
		var spike = verts[Cells / 2, Cells / 2];
		mesh.SetVertexPosition( spike, Center + Vector3.Up * 40 );

		Stroke( mesh, Center ).Dab( Brush( SculptMode.Smooth, radius: 200f, strength: 1f, hardness: 1f ), Center, Vector3.Up );
		Assert.AreEqual( 0f, mesh.GetVertexPosition( spike ).z, 1e-3f, "spike goes to its neighbours' average" );
		Assert.IsTrue( mesh.VertexHandles.Max( v => mesh.GetVertexPosition( v ).z ) < 40f );

		// Border vertices average only along the border, so a straight border stays where it was.
		var corner = mesh.GetVertexPosition( verts[0, 3] );
		Assert.AreEqual( 0f, corner.x, 1e-4f );
		Assert.AreEqual( 3 * Spacing, corner.y, 1e-4f );
	}

	[TestMethod]
	public void PinchDrawsTowardTheCenterAndInvertSpreads()
	{
		var mesh = Grid( out var verts );
		var before = Positions( mesh );
		Stroke( mesh, Center ).Dab( Brush( SculptMode.Pinch, strength: 0.25f ), Center, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
		{
			var d0 = before[v.Index].Distance( Center );
			var d = mesh.GetVertexPosition( v ).Distance( Center );
			Assert.IsTrue( d <= d0 + 1e-4f, "never further" );
			Assert.AreEqual( 0f, mesh.GetVertexPosition( v ).z, 1e-4f, "stays on the surface" );
		}
		var near = verts[Cells / 2 + 1, Cells / 2];
		Assert.IsTrue( mesh.GetVertexPosition( near ).Distance( Center ) < Spacing - 1f );

		var spread = Brush( SculptMode.Pinch, strength: 0.25f );
		spread.Invert = true;
		mesh = Grid( out verts );
		Stroke( mesh, Center ).Dab( spread, Center, Vector3.Up );
		Assert.IsTrue( mesh.GetVertexPosition( verts[Cells / 2 + 1, Cells / 2] ).Distance( Center ) > Spacing + 1f );
	}

	/// <summary>An axis-aligned box, 64 units a side around the origin, faces out.</summary>
	static PolygonMesh Box()
	{
		var mesh = new PolygonMesh();
		var h = 32f;
		var v = mesh.AddVertices(
			new( -h, -h, -h ), new( h, -h, -h ), new( h, h, -h ), new( -h, h, -h ),
			new( -h, -h, h ), new( h, -h, h ), new( h, h, h ), new( -h, h, h ) );
		int[][] faces = [[0, 3, 2, 1], [4, 5, 6, 7], [0, 1, 5, 4], [1, 2, 6, 5], [2, 3, 7, 6], [3, 0, 4, 7]];
		foreach ( var f in faces )
			Assert.IsTrue( mesh.AddFace( f.Select( i => v[i] ).ToArray() ).IsValid );
		foreach ( var face in mesh.FaceHandles )
		{
			mesh.ComputeFaceNormal( face, out var n );
			mesh.GetVerticesConnectedToFace( face, out var fv );
			var c = fv.Aggregate( Vector3.Zero, ( s, x ) => s + mesh.GetVertexPosition( x ) ) / fv.Length;
			Assert.IsTrue( n.Dot( c ) > 0f, "box faces point out" );
		}
		return mesh;
	}

	[TestMethod]
	public void InflateSwellsAlongEachVertexNormal()
	{
		var mesh = Box();
		var before = Positions( mesh );
		var brush = Brush( SculptMode.Inflate, radius: 200f, hardness: 1f );
		brush.PaintBackfacing = true;
		Assert.AreEqual( 8, Stroke( mesh, Vector3.Zero ).Dab( brush, Vector3.Zero, Vector3.Up ) );
		foreach ( var v in mesh.VertexHandles )
		{
			var p0 = before[v.Index];
			var p = mesh.GetVertexPosition( v );
			Assert.IsTrue( (p - p0).Normal.AlmostEqual( p0.Normal, 1e-3f ), "corners move out along their diagonal" );
			Assert.AreEqual( DisplacementEditing.Amplitude * brush.Strength, p.Distance( p0 ), 1e-3f );
		}

		brush.Invert = true;
		Stroke( mesh, Vector3.Zero ).Dab( brush, Vector3.Zero, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
			Assert.IsTrue( mesh.GetVertexPosition( v ).AlmostEqual( before[v.Index], 1e-3f ), "deflate undoes it" );
	}

	[TestMethod]
	public void BackfacingVerticesStayUnlessAsked()
	{
		var mesh = Box();
		var brush = Brush( SculptMode.Raise, radius: 200f, hardness: 1f );
		Assert.AreEqual( 4, Stroke( mesh, new Vector3( 0, 0, 32 ) ).Dab( brush, new Vector3( 0, 0, 32 ), Vector3.Up, Vector3.Up ), "only the top's corners face the hit" );
	}

	[TestMethod]
	public void ClayFillsHollowsUpToAPlane()
	{
		var mesh = Grid( out var verts );
		var pit = verts[Cells / 2, Cells / 2];
		mesh.SetVertexPosition( pit, Center + Vector3.Down * 20 );

		var brush = Brush( SculptMode.Clay, radius: 30f, strength: 0.5f, hardness: 1f );
		var before = Positions( mesh );
		Stroke( mesh, Center ).Dab( brush, Center, Vector3.Up );

		var rises = mesh.VertexHandles.ToDictionary( v => v.Index, v => mesh.GetVertexPosition( v ).z - before[v.Index].z );
		Assert.IsTrue( rises.Values.All( r => r >= -1e-4f ), "clay only builds up" );
		Assert.IsTrue( rises[pit.Index] > rises[verts[Cells / 2 + 1, Cells / 2].Index], "the hollow fills fastest" );
		var top = mesh.VertexHandles.Max( v => mesh.GetVertexPosition( v ).z );
		Assert.IsTrue( top <= DisplacementEditing.Amplitude * brush.Strength + 1e-3f, "no higher than one dab" );

		var cut = brush;
		cut.Invert = true;
		before = Positions( mesh );
		Stroke( mesh, Center ).Dab( cut, Center, Vector3.Up );
		Assert.IsTrue( mesh.VertexHandles.All( v => mesh.GetVertexPosition( v ).z <= before[v.Index].z + 1e-4f ), "inverted clay only cuts" );
	}

	[TestMethod]
	public void NoiseDisplacesAlongTheNormalBothWays()
	{
		var a = Grid( out _ );
		var b = Grid( out _ );
		var brush = Brush( SculptMode.Noise, radius: 60f, strength: 1f, hardness: 1f );
		brush.NoiseScale = 16f;
		Stroke( a, Center ).Dab( brush, Center, Vector3.Up );
		Stroke( b, Center ).Dab( brush, Center, Vector3.Up );

		var heights = new List<float>();
		foreach ( var v in a.VertexHandles )
		{
			var p = a.GetVertexPosition( v );
			Assert.AreEqual( p, b.GetVertexPosition( v ), "the same dab makes the same noise" );
			heights.Add( p.z );
		}
		Assert.IsTrue( heights.Any( z => z > 0.5f ) && heights.Any( z => z < -0.5f ), "up and down" );
		Assert.IsTrue( heights.All( z => MathF.Abs( z ) <= DisplacementEditing.Amplitude + 1e-3f ) );
	}

	[TestMethod]
	public void ErodeWearsSteepSlopesAndLeavesGentleOnes()
	{
		var mesh = Grid( out var verts );
		// A gentle ramp along x: rise 2 per 8 across, under the erode slope.
		foreach ( var v in mesh.VertexHandles )
		{
			var p = mesh.GetVertexPosition( v );
			mesh.SetVertexPosition( v, p.WithZ( p.x * 0.25f ) );
		}
		var ramp = Positions( mesh );
		var spike = verts[Cells / 2, Cells / 2];
		mesh.SetVertexPosition( spike, ramp[spike.Index] + Vector3.Up * 40 );

		var brush = Brush( SculptMode.Erode, radius: 200f, strength: 1f, hardness: 1f );
		var stroke = Stroke( mesh, Center );
		stroke.Dab( brush, Center, Vector3.Up );
		var after = mesh.GetVertexPosition( spike ).z - ramp[spike.Index].z;
		Assert.IsTrue( after < 40f && after > 0f, $"spike wears down, got {after}" );
		foreach ( var v in mesh.VertexHandles )
			if ( v != spike ) Assert.AreEqual( ramp[v.Index].z, mesh.GetVertexPosition( v ).z, 1e-4f, "the ramp stays" );

		for ( int i = 0; i < 40; i++ ) stroke.Dab( brush, Center, Vector3.Up );
		var settled = mesh.GetVertexPosition( spike ).z - ramp[spike.Index].z;
		Assert.IsTrue( settled <= Spacing * DisplacementEditing.ErodeSlope - 2f + 0.1f, $"down to the slope it keeps, got {settled}" );
	}

	[TestMethod]
	public void EraseReturnsToTheBaseSurface()
	{
		var mesh = Grid( out _ );
		var basePositions = Positions( mesh );
		var stroke = Stroke( mesh, Center, basePositions );
		stroke.Dab( Brush( SculptMode.Raise ), Center, Vector3.Up );
		stroke.Dab( Brush( SculptMode.Pinch ), Center + Vector3.Forward * 8, Vector3.Up );
		Assert.IsTrue( mesh.VertexHandles.Any( v => !mesh.GetVertexPosition( v ).AlmostEqual( basePositions[v.Index] ) ) );

		var partial = Brush( SculptMode.Erase, radius: 100f, strength: 0.5f, hardness: 1f );
		var sculpted = Positions( mesh );
		Stroke( mesh, Center, basePositions ).Dab( partial, Center, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
			Assert.IsTrue( mesh.GetVertexPosition( v ).AlmostEqual( Vector3.Lerp( sculpted[v.Index], basePositions[v.Index], 0.5f ), 1e-3f ), "half way back" );

		Stroke( mesh, Center, basePositions ).Dab( Brush( SculptMode.Erase, radius: 100f, strength: 1f, hardness: 1f ), Center, Vector3.Up );
		foreach ( var v in mesh.VertexHandles )
			Assert.IsTrue( mesh.GetVertexPosition( v ).AlmostEqual( basePositions[v.Index], 1e-3f ), "all the way back" );
	}

	[TestMethod]
	public void MoveDragsByTheFalloff()
	{
		var mesh = Grid( out var verts );
		var before = Positions( mesh );
		var brush = Brush( SculptMode.Move, radius: 30f );
		Stroke( mesh, Center ).Dab( brush, Center, Vector3.Up, localMove: new Vector3( 0, 0, 10 ) );
		foreach ( var v in mesh.VertexHandles )
		{
			var w = DisplacementEditing.Weight( SculptFalloff.Linear, 0f, before[v.Index].Distance( Center ) / brush.Radius );
			Assert.AreEqual( 10f * w, mesh.GetVertexPosition( v ).z, 1e-3f );
		}
	}
}
