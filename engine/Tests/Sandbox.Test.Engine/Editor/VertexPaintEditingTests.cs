using Editor;
using Editor.MeshEditor;
using HalfEdgeMesh;
using Sandbox.Internal;
using SceneTests;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests;

/// <summary>
/// The Vertex Paint tool's fill and sample (<see cref="VertexPaintEditing"/>) on a <see cref="PolygonMesh"/>: connected
/// regions stop at sharp bends and excluded faces, fills write every corner of their faces and nothing else, masks and
/// strength mix as the brush does, and samples read the nearest corner.
/// </summary>
[TestClass]
[DoNotParallelize]
public class VertexPaintEditingTests : SceneTest
{
	static readonly Vector4 All = Vector4.One;
	static readonly Color Green = new( 0, 1, 0, 0 );

	/// <summary>
	/// Three floor quads in a row (x 0 to 3), a wall quad standing on the last one's far edge (bent 90 degrees), and a
	/// floor quad of its own at x 10 that shares no edge.
	/// </summary>
	internal static PolygonMesh Room( out FaceHandle[] floor, out FaceHandle wall, out FaceHandle island )
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices(
			new( 0, 0, 0 ), new( 1, 0, 0 ), new( 2, 0, 0 ), new( 3, 0, 0 ),
			new( 0, 1, 0 ), new( 1, 1, 0 ), new( 2, 1, 0 ), new( 3, 1, 0 ),
			new( 3, 0, 1 ), new( 3, 1, 1 ),
			new( 10, 0, 0 ), new( 11, 0, 0 ), new( 11, 1, 0 ), new( 10, 1, 0 ) );

		floor =
		[
			mesh.AddFace( v[0], v[1], v[5], v[4] ),
			mesh.AddFace( v[1], v[2], v[6], v[5] ),
			mesh.AddFace( v[2], v[3], v[7], v[6] ),
		];
		wall = mesh.AddFace( v[7], v[3], v[8], v[9] );
		island = mesh.AddFace( v[10], v[11], v[12], v[13] );

		foreach ( var face in floor.Append( wall ).Append( island ) )
			Assert.IsTrue( face.IsValid );

		return mesh;
	}

	internal static List<HalfEdgeHandle> Corners( PolygonMesh mesh, FaceHandle face )
	{
		Assert.IsTrue( mesh.FindHalfEdgesConnectedToFace( face, out var corners ) );
		return corners;
	}

	internal static void AssertBlend( PolygonMesh mesh, FaceHandle face, Color32 expected )
	{
		foreach ( var corner in Corners( mesh, face ) )
			Assert.AreEqual( expected, mesh.GetVertexBlend( corner ) );
	}

	/// <summary>
	/// At 180 degrees a region is every face sharing edges with the start; at 45 it stops at the wall's bend. A face the
	/// filter refuses blocks the region behind it, and a refused start fills nothing.
	/// </summary>
	[TestMethod]
	public void ConnectedFacesFollowEdgesAndStopAtBends()
	{
		var mesh = Room( out var floor, out var wall, out var island );

		var all = VertexPaintEditing.ConnectedFaces( mesh, floor[0] );
		Assert.AreEqual( floor[0], all[0] );
		CollectionAssert.AreEquivalent( new[] { floor[0], floor[1], floor[2], wall }, all );

		CollectionAssert.AreEquivalent( floor, VertexPaintEditing.ConnectedFaces( mesh, floor[0], 45 ) );
		CollectionAssert.AreEquivalent( new[] { floor[0], floor[1], floor[2], wall }, VertexPaintEditing.ConnectedFaces( mesh, floor[0], 90 ) );
		CollectionAssert.AreEquivalent( new[] { wall }, VertexPaintEditing.ConnectedFaces( mesh, wall, 45 ) );
		CollectionAssert.AreEquivalent( new[] { island }, VertexPaintEditing.ConnectedFaces( mesh, island ) );

		var blocked = VertexPaintEditing.ConnectedFaces( mesh, floor[0], 180, f => f != floor[1] );
		CollectionAssert.AreEquivalent( new[] { floor[0] }, blocked );
	}

	/// <summary>
	/// Filling the floor region with a blend sets every corner of its three faces, including the corners on the wall's
	/// edge, and leaves the wall's own corners and the island as they were.
	/// </summary>
	[TestMethod]
	public void FillWritesEveryCornerOfTheRegionOnly()
	{
		var mesh = Room( out var floor, out var wall, out var island );
		var before = mesh.GetVertexBlend( Corners( mesh, wall )[0] );

		var region = VertexPaintEditing.ConnectedFaces( mesh, floor[0], 45 );
		Assert.AreEqual( 12, VertexPaintEditing.Fill( mesh, region, VertexPaintLayer.Blend, Green, All ) );

		foreach ( var face in floor )
			AssertBlend( mesh, face, new Color32( 0, 255, 0, 0 ) );

		AssertBlend( mesh, wall, before );
		AssertBlend( mesh, island, before );
	}

	/// <summary>
	/// A fill mixes like the brush: masked-off channels keep their value, and strength moves the rest part of the way.
	/// A colour fill keeps alpha at 1 whatever the colour given.
	/// </summary>
	[TestMethod]
	public void FillHonoursMaskStrengthAndLayer()
	{
		var mesh = Room( out var floor, out _, out _ );

		VertexPaintEditing.Fill( mesh, floor, VertexPaintLayer.Blend, new Color( 0, 1, 0, 1 ), All );
		VertexPaintEditing.Fill( mesh, [floor[0]], VertexPaintLayer.Blend, new Color( 1, 0, 0, 0 ), new Vector4( 1, 0, 0, 0 ), 0.5f );

		foreach ( var corner in Corners( mesh, floor[0] ) )
		{
			var blend = mesh.GetVertexBlend( corner );
			Assert.AreEqual( 128, blend.r, 1 );
			Assert.AreEqual( 255, blend.g );
			Assert.AreEqual( 0, blend.b );
			Assert.AreEqual( 255, blend.a );
		}

		AssertBlend( mesh, floor[1], new Color32( 0, 255, 0, 255 ) );

		VertexPaintEditing.Fill( mesh, [floor[2]], VertexPaintLayer.Color, new Color( 1, 0, 0, 0 ), new Vector4( 1, 1, 1, 0 ) );
		foreach ( var corner in Corners( mesh, floor[2] ) )
		{
			Assert.AreEqual( new Color32( 255, 0, 0, 255 ), mesh.GetVertexColor( corner ) );
			Assert.AreEqual( new Color32( 0, 255, 0, 255 ), mesh.GetVertexBlend( corner ), "a colour fill leaves the blend alone" );
		}
	}

	/// <summary>
	/// The eyedropper reads the corner of the face nearest the point from the layer asked for; the same vertex seen from
	/// the wall gives the wall's corner, not the floor's. (Through a moved transform: VertexPaintUndoTests.)
	/// </summary>
	[TestMethod]
	public void SampleReadsTheNearestCornerInWorldSpace()
	{
		var mesh = Room( out var floor, out var wall, out _ );

		foreach ( var corner in Corners( mesh, floor[2] ) )
		{
			var local = mesh.GetVertexPosition( corner.Vertex );
			mesh.SetVertexBlend( corner, new Color( local.x / 3, local.y, 0.25f, 1 ) );
			mesh.SetVertexColor( corner, new Color( 0, local.y, 1, 1 ) );
		}

		VertexPaintEditing.Fill( mesh, [wall], VertexPaintLayer.Blend, new Color( 0, 0, 1, 0 ), All );

		var near31 = VertexPaintEditing.Sample( mesh, floor[2], new Vector3( 2.9f, 0.9f, 0.1f ), VertexPaintLayer.Blend );
		Assert.IsTrue( near31.HasValue );
		Assert.AreEqual( 1f, near31.Value.r, 0.01f );
		Assert.AreEqual( 1f, near31.Value.g, 0.01f );
		Assert.AreEqual( 0.25f, near31.Value.b, 0.01f );

		var near20 = VertexPaintEditing.Sample( mesh, floor[2], new Vector3( 2.2f, 0.1f, 0 ), VertexPaintLayer.Blend ).Value;
		Assert.AreEqual( 2f / 3, near20.r, 0.01f );
		Assert.AreEqual( 0f, near20.g, 0.01f );

		var colour = VertexPaintEditing.Sample( mesh, floor[2], new Vector3( 2.9f, 0.9f, 0 ), VertexPaintLayer.Color ).Value;
		Assert.AreEqual( new Color32( 0, 255, 255, 255 ), colour.ToColor32() );

		var fromWall = VertexPaintEditing.Sample( mesh, wall, new Vector3( 3, 1, 0 ), VertexPaintLayer.Blend ).Value;
		Assert.AreEqual( new Color32( 0, 0, 255, 0 ), fromWall.ToColor32() );

		Assert.IsFalse( VertexPaintEditing.Sample( mesh, FaceHandle.Invalid, Vector3.Zero, VertexPaintLayer.Blend ).HasValue );
	}
}
