using Editor;
using System;
using System.Collections.Generic;
using System.IO;

namespace SceneTests;

/// <summary>
/// The decal tool's placement and conforming overlays (<see cref="SurfaceOverlay"/>): orientation on a surface, decal
/// numbers, overlays cut from the surfaces under them, edits that move, turn and resize them, and overlays the .vmap
/// importer made from Hammer static overlays.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SurfaceOverlayTests
{
	Scene _scene;
	IDisposable _sceneScope;

	[TestInitialize]
	public void Initialize()
	{
		ThreadSafe.MarkMainThread();
		_scene = Scene.CreateEditorScene();
		_scene.WantsSystemScene = false;
		_sceneScope = _scene.Push();
	}

	[TestCleanup]
	public void Cleanup()
	{
		_sceneScope?.Dispose();
		_scene?.Destroy();
	}

	/// <summary>
	/// A mesh of quads, each given counter-clockwise as seen from where it faces.
	/// </summary>
	GameObject Surface( string name, params Vector3[][] quads )
	{
		var mesh = new PolygonMesh();
		foreach ( var quad in quads )
			mesh.AddFace( quad.Select( mesh.AddVertex ).ToArray() );
		var go = new GameObject( _scene, true, name );
		var component = go.Components.Create<MeshComponent>();
		component.Mesh = mesh;
		return go;
	}

	static Vector3[] Floor( float x0, float y0, float x1, float y1, float z ) =>
		[new( x0, y0, z ), new( x1, y0, z ), new( x1, y1, z ), new( x0, y1, z )];

	static float Area( MeshComponent mesh ) =>
		SurfaceOverlay.Triangles( mesh.Mesh, mesh.WorldTransform ).Sum( t => (t.Item2 - t.Item1).Cross( t.Item3 - t.Item1 ).Length * 0.5f );

	static List<Vector3> Points( MeshComponent mesh ) =>
		SurfaceOverlay.Triangles( mesh.Mesh, mesh.WorldTransform ).SelectMany( t => new[] { t.Item1, t.Item2, t.Item3 } ).ToList();

	[TestMethod]
	public void OrientPointsIntoTheSurfaceAndKeepsRoll()
	{
		foreach ( var normal in new[] { Vector3.Up, Vector3.Down, Vector3.Forward, Vector3.Right, new Vector3( 1, 1, 1 ).Normal, new Vector3( 0.2f, 0, 1 ).Normal } )
		{
			foreach ( var roll in new[] { 0f, 30f, -90f, 170f } )
			{
				var rotation = SurfaceOverlay.Orient( normal, roll );
				Assert.IsTrue( rotation.Forward.AlmostEqual( -normal, 0.0001f ), $"{normal}: forward {rotation.Forward}" );
				Assert.AreEqual( roll, SurfaceOverlay.RollOf( rotation ), 0.01f, $"{normal} roll {roll}" );
			}
		}
		// Walls keep the texture's top up, floors keep it along world forward.
		Assert.IsTrue( SurfaceOverlay.Orient( Vector3.Right ).Up.AlmostEqual( Vector3.Up, 0.0001f ) );
		Assert.IsTrue( SurfaceOverlay.Orient( Vector3.Up ).Up.AlmostEqual( Vector3.Forward, 0.0001f ) );
	}

	[TestMethod]
	public void DecalNumbersAreWorldSizeRotationAndDepth()
	{
		var go = new GameObject( _scene, true, "Decal" );
		var decal = go.Components.Create<Decal>();
		decal.Decals = [new DecalDefinition { Width = 32, Height = 16 }];
		SurfaceOverlay.WriteDecal( decal, new Vector2( 64, 48 ), 45, 12 );
		Assert.AreEqual( new Vector2( 2, 3 ), decal.Size );
		Assert.IsTrue( decal.Rotation.IsConstant );
		var (size, rotation, depth) = SurfaceOverlay.ReadDecal( decal );
		Assert.AreEqual( new Vector2( 64, 48 ), size );
		Assert.AreEqual( 45, rotation );
		Assert.AreEqual( 12, depth );
	}

	[TestMethod]
	public void OverlayLiesOnTheFloorUnderIt()
	{
		Surface( "Floor", Floor( -128, -128, 128, 128, 0 ) );
		var go = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( new Vector3( 10, 20, 4 ), SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 64, 32 ) );
		var mesh = go.Components.Get<MeshComponent>();
		Assert.IsTrue( SurfaceOverlay.IsOverlay( go ) );
		Assert.AreEqual( MeshComponent.CollisionType.None, mesh.Collision );
		Assert.AreEqual( 64 * 32, Area( mesh ), 1 );
		foreach ( var p in Points( mesh ) ) Assert.AreEqual( 0, p.z, 0.001f, $"{p}" );
		// On a floor the texture's width runs across world Y and its height along world X.
		var bounds = mesh.Mesh.CalculateBounds( mesh.WorldTransform );
		Assert.AreEqual( 32, bounds.Size.x, 0.01f );
		Assert.AreEqual( 64, bounds.Size.y, 0.01f );
		foreach ( var face in mesh.Mesh.FaceHandles )
		{
			mesh.Mesh.GetFaceVerticesConnectedToFace( face, out var edges );
			foreach ( var edge in edges )
			{
				var uv = mesh.Mesh.GetTextureCoord( edge );
				Assert.IsTrue( uv.x is > -0.001f and < 1.001f && uv.y is > -0.001f and < 1.001f, $"{uv}" );
			}
		}
		Assert.AreEqual( SurfaceOverlay.DefaultDepth, SurfaceOverlay.DepthOf( mesh, SurfaceOverlay.FrameOf( mesh ) ) );
		Assert.AreEqual( 64, SurfaceOverlay.SizeOf( mesh ).x, 0.01f );
		Assert.AreEqual( 32, SurfaceOverlay.SizeOf( mesh ).y, 0.01f );
	}

	[TestMethod]
	public void OverlayConformsOverAStep()
	{
		Surface( "Low", Floor( -128, -128, 0, 128, 0 ) );
		Surface( "High", Floor( 0, -128, 128, 128, 8 ) );
		var go = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( new Vector3( 0, 0, 4 ), SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 64, 64 ), 32 );
		var points = Points( go.Components.Get<MeshComponent>() );
		Assert.IsTrue( points.Any( p => p.z.AlmostEqual( 0, 0.001f ) ) );
		Assert.IsTrue( points.Any( p => p.z.AlmostEqual( 8, 0.001f ) ) );
		Assert.IsTrue( points.All( p => p.z.AlmostEqual( 0, 0.001f ) || p.z.AlmostEqual( 8, 0.001f ) ) );
		// Too shallow to reach the upper floor from below it: only the lower half.
		var shallow = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( new Vector3( 0, 0, 0 ), SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 64, 64 ), 4 );
		Assert.AreEqual( 64 * 32, Area( shallow.Components.Get<MeshComponent>() ), 1 );
	}

	/// <summary>
	/// An overlay over a curb wraps down its side: it's still read back in the frame it was made in, at the size it was
	/// made, and editing it again doesn't grow it.
	/// </summary>
	[TestMethod]
	public void OverlayOverAnEdgeKeepsItsFrameAndSize()
	{
		// A curb 8 high along x = 0, the road below it at x > 0, with the riser facing +x
		Surface( "Curb", Floor( -128, -128, 0, 128, 8 ), [new( 0, -128, 0 ), new( 0, 128, 0 ), new( 0, 128, 8 ), new( 0, -128, 8 )] );
		Surface( "Road", Floor( 0, -128, 128, 128, 0 ) );
		var made = new Transform( new Vector3( 0, 0, 8 ), SurfaceOverlay.Orient( Vector3.Up ) );
		var go = SurfaceOverlay.CreateOverlay( _scene, null, made, new Vector2( 32, 32 ), 32 );
		var mesh = go.Components.Get<MeshComponent>();
		Assert.IsTrue( Points( mesh ).Any( p => p.z.AlmostEqual( 0, 0.001f ) ) && Points( mesh ).Any( p => p.z.AlmostEqual( 8, 0.001f ) ), "it lies on the curb and the road" );

		var frame = SurfaceOverlay.FrameOf( mesh );
		Assert.IsTrue( frame.Rotation.Forward.AlmostEqual( Vector3.Down, 0.001f ), $"read back facing {-frame.Rotation.Forward}" );
		Assert.AreEqual( 32, SurfaceOverlay.SizeOf( mesh ).x, 0.05f );
		Assert.AreEqual( 32, SurfaceOverlay.SizeOf( mesh ).y, 0.05f );

		for ( int i = 0; i < 3; i++ )
			Assert.IsTrue( SurfaceOverlay.Edit( mesh, SurfaceOverlay.FrameOf( mesh ), Vector2.One, 32 ) );
		Assert.AreEqual( 32, SurfaceOverlay.SizeOf( mesh ).x, 0.05f, "edits don't grow it" );
		Assert.AreEqual( 32, SurfaceOverlay.SizeOf( mesh ).y, 0.05f, "edits don't grow it" );
	}

	/// <summary>
	/// An overlay on a floor that also lands on a sloped strut crossing just above it (as on ad_billboard_a's beams): it
	/// is read back in the floor's frame, not one tilted towards the strut, at the size it was made, and edits keep it.
	/// </summary>
	[TestMethod]
	public void OverlayUnderACrossingSlopeKeepsTheFloorsFrame()
	{
		Surface( "Floor", Floor( -64, -64, 64, 64, 0 ) );
		Surface( "Strut", new Vector3[] { new( -4, 8, 4 ), new( -4, -8, 12 ), new( 4, -8, 12 ), new( 4, 8, 4 ) } );
		var go = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( new Vector3( 0, 0, 2 ), SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 16, 16 ), 32 );
		var mesh = go.Components.Get<MeshComponent>();
		Assert.IsTrue( Points( mesh ).Any( p => p.z > 4 ), "it lands on the strut too" );

		var frame = SurfaceOverlay.FrameOf( mesh );
		Assert.IsTrue( frame.Rotation.Forward.AlmostEqual( Vector3.Down, 0.001f ), $"read back facing {-frame.Rotation.Forward}" );
		Assert.AreEqual( 16, SurfaceOverlay.SizeOf( mesh ).x, 0.05f );
		Assert.AreEqual( 16, SurfaceOverlay.SizeOf( mesh ).y, 0.05f );

		Assert.IsTrue( SurfaceOverlay.Edit( mesh, SurfaceOverlay.FrameOf( mesh ), new Vector2( 1.5f, 1 ), 32 ) );
		Assert.AreEqual( 24, SurfaceOverlay.SizeOf( mesh ).x, 0.05f );
		Assert.AreEqual( 16, SurfaceOverlay.SizeOf( mesh ).y, 0.05f );
	}

	[TestMethod]
	public void EditMovesAnOverlayOntoAWallFollowingItsNormal()
	{
		Surface( "Floor", Floor( -128, -128, 128, 128, 0 ) );
		// A wall at x = 100 facing -x.
		Surface( "Wall", new Vector3[] { new( 100, -128, 0 ), new( 100, -128, 128 ), new( 100, 128, 128 ), new( 100, 128, 0 ) } );
		var go = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( Vector3.Zero, SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 64, 32 ) );
		var mesh = go.Components.Get<MeshComponent>();

		var frame = new Transform( new Vector3( 100, 0, 64 ), SurfaceOverlay.Orient( Vector3.Backward, 90 ) );
		Assert.IsTrue( SurfaceOverlay.Edit( mesh, frame, Vector2.One, SurfaceOverlay.DefaultDepth ) );
		Assert.IsTrue( go.WorldRotation.Forward.AlmostEqual( Vector3.Forward, 0.0001f ) );
		Assert.AreEqual( 90, SurfaceOverlay.RollOf( go.WorldRotation ), 0.01f );
		Assert.AreEqual( 64 * 32, Area( mesh ), 1 );
		foreach ( var p in Points( mesh ) ) Assert.AreEqual( 100, p.x, 0.001f, $"{p}" );
		// Turned 90 degrees on the wall: the width now runs up it.
		var bounds = mesh.Mesh.CalculateBounds( mesh.WorldTransform );
		Assert.AreEqual( 64, bounds.Size.z, 0.01f );
		Assert.AreEqual( 32, bounds.Size.y, 0.01f );
	}

	[TestMethod]
	public void RepeatedEditsKeepOneGuideFace()
	{
		// A floor of 8 x 8 quads: every move cuts the overlay along different edges.
		var quads = new List<Vector3[]>();
		for ( int x = 0; x < 8; x++ )
			for ( int y = 0; y < 8; y++ )
				quads.Add( Floor( -128 + x * 32, -128 + y * 32, -96 + x * 32, -96 + y * 32, 0 ) );
		Surface( "Grid", quads.ToArray() );
		var go = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( Vector3.Zero, SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 64, 32 ) );
		var mesh = go.Components.Get<MeshComponent>();
		int faces = mesh.Mesh.FaceHandles.Count();

		for ( int i = 1; i <= 6; i++ )
		{
			var frame = new Transform( new Vector3( i * 3.3f, i * -2.1f, 0 ), SurfaceOverlay.Orient( Vector3.Up, i * 7 ) );
			Assert.IsTrue( SurfaceOverlay.Edit( mesh, frame, Vector2.One, SurfaceOverlay.DefaultDepth ) );
			Assert.AreEqual( 1, SurfaceOverlay.ReadGuide( mesh, SurfaceOverlay.FrameOf( mesh ) ).Faces.Count, $"edit {i}" );
			Assert.AreEqual( 64 * 32, Area( mesh ), 1, $"edit {i}" );
		}
		Assert.IsTrue( mesh.Mesh.FaceHandles.Count() < faces * 4, $"{faces} faces became {mesh.Mesh.FaceHandles.Count()}" );

		// Twice as wide: twice the area, the texture stretched across it.
		Assert.IsTrue( SurfaceOverlay.Edit( mesh, SurfaceOverlay.FrameOf( mesh ), new Vector2( 2, 1 ), SurfaceOverlay.DefaultDepth ) );
		Assert.AreEqual( 2 * 64 * 32, Area( mesh ), 2 );
		Assert.AreEqual( 128, SurfaceOverlay.SizeOf( mesh ).x, 0.05f );
	}

	[TestMethod]
	public void OverlaysDoNotLandOnOtherOverlays()
	{
		Surface( "Floor", Floor( -128, -128, 128, 128, 0 ) );
		SurfaceOverlay.CreateOverlay( _scene, null, new Transform( Vector3.Zero, SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 64, 64 ) );
		var second = SurfaceOverlay.CreateOverlay( _scene, null, new Transform( Vector3.Zero, SurfaceOverlay.Orient( Vector3.Up ) ), new Vector2( 32, 32 ) );
		Assert.AreEqual( 32 * 32, Area( second.Components.Get<MeshComponent>() ), 1 );
	}

	/// <summary>
	/// A Hammer quad mesh as a .vmap stores it: half-edge streams and per-corner texture coordinates.
	/// </summary>
	internal static string QuadMesh( string type, string name, Vector3[] corners, Vector2[] uvs, string material, string extra = "" )
	{
		static string Ints( params int[] values ) => string.Join( ", ", values.Select( v => $"\"{v}\"" ) );
		static string Stream( string semantic, string type, IEnumerable<string> values ) => $$"""
			"CDmePolygonMeshDataStream" { "standardAttributeName" "string" "{{semantic}}" "semanticName" "string" "{{semantic}}" "semanticIndex" "int" "0"
				"vertexBufferLocation" "int" "0" "dataStateFlags" "int" "0" "subdivisionBinding" "element" "" "data" "{{type}}_array" [ {{string.Join( ", ", values.Select( v => $"\"{v}\"" ) )}} ] }
			""";
		static string Array( string name, int size, string streams ) => $$"""
			"{{name}}" "CDmePolygonMeshDataArray" { "size" "int" "{{size}}" "streams" "element_array" [ {{streams}} ] }
			""";
		static string F( float v ) => v.ToString( System.Globalization.CultureInfo.InvariantCulture );
		// Half-edge i runs from corner i to corner i + 1 around the face; 4 + i is its opposite, on the boundary.
		var ends = Enumerable.Range( 0, 4 ).Select( i => (i + 1) % 4 ).Concat( Enumerable.Range( 0, 4 ) ).ToArray();
		var opposites = Enumerable.Range( 0, 8 ).Select( i => (i + 4) % 8 ).ToArray();
		var next = Enumerable.Range( 0, 4 ).Select( i => (i + 1) % 4 ).Concat( Enumerable.Range( 0, 4 ).Select( i => 4 + (i + 3) % 4 ) ).ToArray();
		var faces = Enumerable.Repeat( 0, 4 ).Concat( Enumerable.Repeat( -1, 4 ) ).ToArray();
		return $$"""
			"{{type}}" { "name" "string" "{{name}}" "origin" "vector3" "0 0 0" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "{{Math.Abs( name.GetHashCode() % 1000 ) + 2}}"
				{{extra}}
				"meshData" "CDmePolygonMesh" {
					"vertexEdgeIndices" "int_array" [ {{Ints( 0, 1, 2, 3 )}} ]
					"vertexDataIndices" "int_array" [ {{Ints( 0, 1, 2, 3 )}} ]
					"edgeVertexIndices" "int_array" [ {{Ints( ends )}} ]
					"edgeOppositeIndices" "int_array" [ {{Ints( opposites )}} ]
					"edgeNextIndices" "int_array" [ {{Ints( next )}} ]
					"edgeFaceIndices" "int_array" [ {{Ints( faces )}} ]
					"edgeDataIndices" "int_array" [ {{Ints( 0, 1, 2, 3, 0, 1, 2, 3 )}} ]
					"edgeVertexDataIndices" "int_array" [ {{Ints( 1, 2, 3, 0, 0, 0, 0, 0 )}} ]
					"faceEdgeIndices" "int_array" [ {{Ints( 0 )}} ]
					"faceDataIndices" "int_array" [ {{Ints( 0 )}} ]
					"materials" "string_array" [ "{{material}}" ]
					{{Array( "vertexData", 4, Stream( "position", "vector3", corners.Select( c => $"{F( c.x )} {F( c.y )} {F( c.z )}" ) ) )}}
					{{Array( "faceVertexData", 4, Stream( "texcoord", "vector2", uvs.Select( c => $"{F( c.x )} {F( c.y )}" ) ) )}}
					{{Array( "edgeData", 4, "" )}}
					{{Array( "faceData", 1, Stream( "materialindex", "int", ["0"] ) + ", " + Stream( "flags", "int", ["0"] ) )}}
				}
			}
			""";
	}

	/// <summary>
	/// A Hammer static overlay over a floor mesh, through the .vmap importer: the converted overlay is found as one,
	/// lies on the floor, and moves, turns and resizes like an overlay the tool made.
	/// </summary>
	[TestMethod]
	public void ImporterOverlaysEditTheSameWay()
	{
		var floor = QuadMesh( "CMapMesh", "floor", [new( -256, -256, 0 ), new( 256, -256, 0 ), new( 256, 256, 0 ), new( -256, 256, 0 )],
			[Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero], "materials/dev/reflectivity_30.vmat" );
		// A 64 x 32 guide floating 8 units above the floor.
		var overlay = QuadMesh( "CMapStaticOverlay", "road line", [new( -16, -32, 8 ), new( 16, -32, 8 ), new( 16, 32, 8 ), new( -16, 32, 8 )],
			[new( 0, 1 ), new( 0, 0 ), new( 1, 0 ), new( 1, 1 )], "materials/default/white.vmat", "\"projectionFar\" \"float\" \"32\"" );
		var text = $$"""
			<!-- dmx encoding keyvalues2 4 format vmap 29 -->
			"CMapRootElement" { "id" "elementid" "{{Guid.NewGuid()}}" "isprefab" "bool" "0"
				"world" "CMapWorld" { "id" "elementid" "{{Guid.NewGuid()}}" "name" "string" "world" "origin" "vector3" "0 0 0" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "1"
					"children" "element_array" [ {{floor}}, {{overlay}} ]
				}
			}
			""";
		var folder = Directory.CreateTempSubdirectory( "overlayvmap" );
		try
		{
			var file = Path.Combine( folder.FullName, "overlay.vmap" );
			File.WriteAllText( file, text );
			using var import = new Editor.VmapImport.MapSceneImporter.InMemoryImport( file, folder.CreateSubdirectory( "assets" ).FullName );
			using var scope = import.Scene.Push();
			// The in-memory import leaves its world disabled, as a scene that hasn't been opened yet.
			foreach ( var o in import.Scene.GetAllObjects( false ) ) o.Enabled = true;
			var overlays = import.Scene.GetAllComponents<MeshComponent>().Where( x => SurfaceOverlay.IsOverlay( x.GameObject ) ).ToList();
			Assert.AreEqual( 1, overlays.Count );
			var mesh = overlays[0];
			Assert.AreEqual( 64 * 32, Area( mesh ), 1 );
			foreach ( var p in Points( mesh ) ) Assert.AreEqual( 0, p.z, 0.001f );

			var frame = SurfaceOverlay.FrameOf( mesh );
			Assert.IsTrue( frame.Rotation.Forward.AlmostEqual( Vector3.Down, 0.0001f ) );
			Assert.IsTrue( frame.Position.AlmostEqual( Vector3.Zero, 0.01f ), $"{frame.Position}" );
			Assert.AreEqual( 64 * 32, SurfaceOverlay.SizeOf( mesh ).x * SurfaceOverlay.SizeOf( mesh ).y, 1 );
			Assert.AreEqual( 1, SurfaceOverlay.ReadGuide( mesh, frame ).Faces.Count );

			// Moved along the floor, turned and made twice as long.
			var moved = new Transform( new Vector3( 100, 50, 0 ), SurfaceOverlay.Orient( Vector3.Up, SurfaceOverlay.RollOf( frame.Rotation ) + 45 ) );
			Assert.IsTrue( SurfaceOverlay.Edit( mesh, moved, new Vector2( 1, 2 ), SurfaceOverlay.DefaultDepth ) );
			Assert.AreEqual( 2 * 64 * 32, Area( mesh ), 2 );
			foreach ( var p in Points( mesh ) ) Assert.AreEqual( 0, p.z, 0.001f );
			Assert.IsTrue( mesh.GameObject.Tags.Has( SurfaceOverlay.Tag ) );
			var centre = mesh.Mesh.CalculateBounds( mesh.WorldTransform ).Center;
			Assert.IsTrue( centre.WithZ( 0 ).Distance( new Vector3( 100, 50, 0 ) ) < 0.5f, $"{centre}" );
		}
		finally
		{
			folder.Delete( true );
		}
	}
}
