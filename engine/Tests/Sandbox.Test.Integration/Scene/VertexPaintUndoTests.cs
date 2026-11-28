using Editor;
using Editor.MeshEditor;
using HalfEdgeMesh;
using Sandbox.Internal;
using System;
using System.Collections.Generic;

namespace SceneTests;

/// <summary>
/// The Vertex Paint tool's fill and sample (<see cref="VertexPaintEditing"/>) on a mesh component in an editor scene:
/// a fill is one undo step, and the eyedropper finds corners in world space through the component's transform. The
/// mesh-only cases are VertexPaintEditingTests (Engine).
/// </summary>
[TestClass]
[DoNotParallelize]
public class VertexPaintUndoTests
{
	Scene _scene;
	EditingSession _session;
	TypeLibrary _previousTypeLibrary;
	IDisposable _sceneScope;
	IDisposable _undoSounds;

	sealed class EditingSession( Scene scene ) : GameEditorSession( null, scene )
	{
		public override bool IsPlaying => false;
	}

	[TestInitialize]
	public void Initialize()
	{
		ThreadSafe.MarkMainThread();
		_previousTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );
		_scene = Scene.CreateEditorScene();
		_scene.WantsSystemScene = false;
		_sceneScope = _scene.Push();
		_session = new EditingSession( _scene );
		_undoSounds = _session.SuppressUndoSounds();
	}

	[TestCleanup]
	public void Cleanup()
	{
		_undoSounds?.Dispose();
		_sceneScope?.Dispose();
		_session?.Destroy();
		_scene?.Destroy();
		Game.TypeLibrary = _previousTypeLibrary;
	}

	/// <summary>
	/// Two floor quads and a wall quad standing on the second one's far edge, on a mesh component at x 100.
	/// </summary>
	MeshComponent Room( out FaceHandle[] floor, out FaceHandle wall )
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices(
			new( 0, 0, 0 ), new( 1, 0, 0 ), new( 2, 0, 0 ),
			new( 0, 1, 0 ), new( 1, 1, 0 ), new( 2, 1, 0 ),
			new( 2, 0, 1 ), new( 2, 1, 1 ) );

		floor = [mesh.AddFace( v[0], v[1], v[4], v[3] ), mesh.AddFace( v[1], v[2], v[5], v[4] )];
		wall = mesh.AddFace( v[5], v[2], v[6], v[7] );

		var go = new GameObject( _scene, true, "Room" ) { WorldPosition = new Vector3( 100, 0, 0 ) };
		var component = go.Components.Create<MeshComponent>();
		component.Collision = MeshComponent.CollisionType.None;
		component.Mesh = mesh;
		return component;
	}

	static List<HalfEdgeHandle> Corners( PolygonMesh mesh, FaceHandle face )
	{
		Assert.IsTrue( mesh.FindHalfEdgesConnectedToFace( face, out var corners ) );
		return corners;
	}

	static void AssertBlend( PolygonMesh mesh, FaceHandle face, Color32 expected )
	{
		foreach ( var corner in Corners( mesh, face ) )
			Assert.AreEqual( expected, mesh.GetVertexBlend( corner ) );
	}

	/// <summary>
	/// Filling the floor region is one undo step: undo puts every corner back, redo fills it again, and the wall is
	/// never touched.
	/// </summary>
	[TestMethod]
	public void FillIsOneUndoStep()
	{
		var component = Room( out var floor, out var wall );
		var before = component.Mesh.GetVertexBlend( Corners( component.Mesh, floor[0] )[0] );
		var green = new Color32( 0, 255, 0, 0 );

		var region = VertexPaintEditing.ConnectedFaces( component.Mesh, floor[0], 45 );
		CollectionAssert.AreEquivalent( floor, region );
		Assert.AreEqual( 8, VertexPaintEditing.Fill( _session, component, region, VertexPaintLayer.Blend, new Color( 0, 1, 0, 0 ), Vector4.One ) );
		AssertBlend( component.Mesh, floor[1], green );

		Assert.IsTrue( _session.UndoSystem.Undo() );
		foreach ( var face in floor )
			AssertBlend( component.Mesh, face, before );

		Assert.IsTrue( _session.UndoSystem.Redo() );
		foreach ( var face in floor )
			AssertBlend( component.Mesh, face, green );
		AssertBlend( component.Mesh, wall, before );
	}

	/// <summary>
	/// The eyedropper takes world positions: on the component at x 100, a point by the floor's far corner picks that
	/// corner's blend and colour.
	/// </summary>
	[TestMethod]
	public void SampleFindsCornersThroughTheTransform()
	{
		var component = Room( out var floor, out _ );
		var mesh = component.Mesh;
		mesh.Transform = component.WorldTransform; // as the component keeps it when it builds

		foreach ( var corner in Corners( mesh, floor[1] ) )
		{
			var local = mesh.GetVertexPosition( corner.Vertex );
			mesh.SetVertexBlend( corner, new Color( local.x / 2, local.y, 0, 1 ) );
			mesh.SetVertexColor( corner, new Color( 0, local.y, 1, 1 ) );
		}

		var blend = VertexPaintEditing.Sample( mesh, floor[1], new Vector3( 101.9f, 0.9f, 0 ), VertexPaintLayer.Blend ).Value;
		Assert.AreEqual( 1f, blend.r, 0.01f );
		Assert.AreEqual( 1f, blend.g, 0.01f );

		var colour = VertexPaintEditing.Sample( mesh, floor[1], new Vector3( 101.1f, 0.1f, 0 ), VertexPaintLayer.Color ).Value;
		Assert.AreEqual( new Color32( 0, 0, 255, 255 ), colour.ToColor32() );

		var nearOrigin = VertexPaintEditing.NearestCorner( mesh, floor[0], new Vector3( 100, 0, 0 ) );
		Assert.AreEqual( Vector3.Zero, mesh.GetVertexPosition( nearOrigin.Vertex ) );
	}
}
