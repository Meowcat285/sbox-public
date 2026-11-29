using Editor;
using Sandbox.Clutter;
using Sandbox.Internal;
using System;
using System.IO;

namespace SceneTests;

/// <summary>
/// The Clutter tool's brush in a scene (<see cref="ClutterSpray"/>): stamps paint the definition's density onto ground,
/// constant density keeps a second stamp on the same spot from stacking, and Reproject puts painted clutter (model
/// instances and prefab objects) back on ground that moved, deleting what has nothing under it. Props Hammer's asset
/// spray placed import as painted clutter objects the tool handles the same way.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ClutterSprayTests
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
	/// A flat slab 2000 units square whose top is at <paramref name="top"/>, centred on the origin, and a post in its far
	/// corner standing 300 above it, so the scene's bounds (the span the scatterer's ground traces start from) reach above
	/// the ground.
	/// </summary>
	GameObject Ground( float top )
	{
		var go = new GameObject( _scene, true, "ground" );
		go.WorldPosition = new Vector3( 0, 0, top - 8 );
		go.Components.Create<BoxCollider>().Scale = new Vector3( 2000, 2000, 16 );

		var post = new GameObject( _scene, true, "post" );
		post.WorldPosition = new Vector3( 980, 980, top + 150 );
		post.Components.Create<BoxCollider>().Scale = new Vector3( 20, 20, 300 );
		return go;
	}

	static ClutterDefinition Boxes( float density ) => Boxes( density, false );

	ClutterGridSystem System() => _scene.GetSystem<ClutterGridSystem>() ?? throw new InvalidOperationException( "no ClutterGridSystem" );

	[TestMethod]
	public void StampsPaintOnTheGroundAndConstantDensityDoesNotStack()
	{
		Ground( 40f );
		var system = System();
		var definition = Boxes( 20f );
		var stamp = new ClutterStamp( new Vector3( 0, 0, 40 ), 256f, 1f, 0f, true );

		var first = ClutterSpray.Paint( system, definition, stamp, 1 );
		Assert.IsTrue( first > 100, $"first stamp placed {first}" );
		var instances = system.Storage.GetInstances( Model.Cube.ResourcePath );
		Assert.AreEqual( first, instances.Count );
		Assert.IsTrue( instances.All( x => MathF.Abs( x.Position.z - 40f ) < 0.1f ), "every instance stands on the ground" );
		Assert.IsTrue( instances.All( x => new Vector2( x.Position.x, x.Position.y ).Length <= 256f ), "every instance is inside the brush" );

		var again = ClutterSpray.Paint( system, definition, stamp, 2 );
		Assert.IsTrue( again < 0.1f * first, $"a second stamp on the same spot added {again} to {first}" );

		var stacked = ClutterSpray.Paint( system, definition, stamp with { ConstantDensity = false }, 3 );
		Assert.IsTrue( stacked > 0.8f * first, $"without constant density a stamp adds {stacked}" );
	}

	[TestMethod]
	public void ReprojectMovesPaintedClutterOntoMovedGroundAndRemovesWhatHasNone()
	{
		var ground = Ground( 0f );
		var system = System();
		var path = Model.Cube.ResourcePath;
		var tilted = Rotation.FromYaw( 30 );
		system.Storage.AddInstance( path, new Vector3( 0, 0, 0 ), tilted, 1.5f );
		system.Storage.AddInstance( path, new Vector3( 300, -200, 0 ), Rotation.Identity );
		system.Storage.AddInstance( path, new Vector3( 5000, 0, 0 ), Rotation.Identity );

		var prefab = new GameObject( _scene, true, "painted prefab" );
		prefab.WorldPosition = new Vector3( -400, 100, 0 );
		prefab.Tags.Add( "clutter_painted" );
		var child = new GameObject( prefab, true, "part" );
		child.LocalPosition = new Vector3( 0, 0, 10 );
		system.Flush();

		// Nothing moved yet: all but the one off the ground stay, and that one goes.
		var settled = ClutterSpray.Reproject( system );
		Assert.AreEqual( new ClutterReprojectResult( 0, 1, 3 ), settled );
		Assert.AreEqual( 2, system.Storage.TotalCount );

		// Raise the ground by 48: everything climbs onto it, keeping rotation and scale; the prefab's part comes along.
		ground.WorldPosition += Vector3.Up * 48;
		var raised = ClutterSpray.Reproject( system );
		Assert.AreEqual( new ClutterReprojectResult( 3, 0, 0 ), raised );

		var instances = system.Storage.GetInstances( path ).OrderBy( x => x.Position.x ).ToArray();
		Assert.AreEqual( new Vector3( 0, 0, 48 ), instances[0].Position );
		Assert.AreEqual( new Vector3( 300, -200, 48 ), instances[1].Position );
		Assert.AreEqual( 1.5f, instances[0].Scale );
		Assert.IsTrue( instances[0].Rotation.Distance( tilted ) < 0.01f );
		Assert.AreEqual( new Vector3( -400, 100, 48 ), prefab.WorldPosition );
		Assert.AreEqual( 58f, child.WorldPosition.z, 1e-3f );

		// Lower it below where it started: they follow it down, and a second pass leaves them.
		ground.WorldPosition += Vector3.Down * 100;
		Assert.AreEqual( new ClutterReprojectResult( 3, 0, 0 ), ClutterSpray.Reproject( system ) );
		Assert.IsTrue( system.Storage.GetInstances( path ).All( x => MathF.Abs( x.Position.z + 52f ) < 0.01f ) );
		Assert.AreEqual( new ClutterReprojectResult( 0, 0, 3 ), ClutterSpray.Reproject( system ) );

		// Take the ground away: all of it goes.
		ground.Enabled = false;
		Assert.AreEqual( new ClutterReprojectResult( 0, 3, 0 ), ClutterSpray.Reproject( system ) );
		Assert.AreEqual( 0, system.Storage.TotalCount );
	}

	/// <summary>
	/// Each instance looks along its own up axis, so clutter painted on a wall goes back to the wall.
	/// </summary>
	[TestMethod]
	public void ReprojectFollowsEachInstancesUpAxis()
	{
		var wall = new GameObject( _scene, true, "wall" );
		wall.WorldPosition = new Vector3( 100, 0, 500 );
		wall.Components.Create<BoxCollider>().Scale = new Vector3( 16, 2000, 2000 );
		var system = System();

		// Painted on the wall's face (x 108), facing +x, before the wall moved out by 30.
		var onWall = Rotation.FromToRotation( Vector3.Up, Vector3.Forward );
		system.Storage.AddInstance( Model.Cube.ResourcePath, new Vector3( 108, 50, 400 ), onWall );
		system.Flush();
		wall.WorldPosition += Vector3.Forward * 30;

		Assert.AreEqual( new ClutterReprojectResult( 1, 0, 0 ), ClutterSpray.Reproject( system ) );
		var moved = system.Storage.GetInstances( Model.Cube.ResourcePath )[0].Position;
		Assert.AreEqual( 138f, moved.x, 0.01f );
		Assert.AreEqual( 50f, moved.y, 0.01f );
		Assert.AreEqual( 400f, moved.z, 0.01f );
	}

	GameObject Box( string name, Vector3 center, Vector3 size )
	{
		var go = new GameObject( _scene, true, name );
		go.WorldPosition = center;
		go.Components.Create<BoxCollider>().Scale = size;
		return go;
	}

	/// <summary>
	/// A closed room 1200 square inside, floor top at 0, ceiling underside at 160 and a roof 16 over it, walls 16 thick
	/// with inner faces at x and y = ±600; a tall tower outside reaches the scene's bounds up to 1000.
	/// </summary>
	void Room()
	{
		Box( "floor", new Vector3( 0, 0, -8 ), new Vector3( 1232, 1232, 16 ) );
		Box( "ceiling", new Vector3( 0, 0, 168 ), new Vector3( 1232, 1232, 16 ) );
		Box( "wall +x", new Vector3( 608, 0, 80 ), new Vector3( 16, 1232, 160 ) );
		Box( "wall -x", new Vector3( -608, 0, 80 ), new Vector3( 16, 1232, 160 ) );
		Box( "wall +y", new Vector3( 0, 608, 80 ), new Vector3( 1232, 16, 160 ) );
		Box( "wall -y", new Vector3( 0, -608, 80 ), new Vector3( 1232, 16, 160 ) );
		Box( "tower", new Vector3( 2000, 2000, 500 ), new Vector3( 50, 50, 1000 ) );
	}

	static ClutterDefinition Boxes( float density, bool align ) => new()
	{
		Entries = [new ClutterEntry { Model = Model.Cube }],
		Scatterer = new SimpleScatterer { Density = density, Scale = new RangedFloat( 1f, 1f ), AlignToNormal = align }
	};

	/// <summary>
	/// Indoors, a brush bigger than the room is high paints the floor under it, not the roof: the traces start under the
	/// ceiling. Before, they started at the top of the scene and every instance landed on the roof at 176.
	/// </summary>
	[TestMethod]
	public void StampOnAFloorIndoorsPaintsTheFloorNotTheRoof()
	{
		Room();
		var system = System();
		var stamp = new ClutterStamp( new Vector3( 100, -50, 0 ), 256f, Normal: Vector3.Up );

		var placed = ClutterSpray.Paint( system, Boxes( 20f ), stamp, 1 );
		Assert.IsTrue( placed > 100, $"placed {placed}" );
		var instances = system.Storage.GetInstances( Model.Cube.ResourcePath );
		Assert.AreEqual( placed, instances.Count );
		Assert.IsTrue( instances.All( x => MathF.Abs( x.Position.z ) < 0.1f ), "every instance is on the floor: " + string.Join( ", ", instances.Where( x => MathF.Abs( x.Position.z ) >= 0.1f ).Take( 5 ).Select( x => x.Position ) ) );
		Assert.IsTrue( instances.All( x => new Vector2( x.Position.x - 100, x.Position.y + 50 ).Length <= 256f ), "inside the brush" );
		Assert.IsTrue( instances.All( x => x.Rotation.Up.z > 0.999f ), "standing up" );

		// A stamp with no normal (the old call) is a floor stamp too.
		system.ClearAllPainted();
		var plain = ClutterSpray.Paint( system, Boxes( 20f ), stamp with { Normal = default }, 1 );
		Assert.AreEqual( placed, plain );
		Assert.IsTrue( system.Storage.GetInstances( Model.Cube.ResourcePath ).All( x => MathF.Abs( x.Position.z ) < 0.1f ) );

		// Against a wall, the part of the circle in and past the wall finds nothing: not the wall's top, nor the roof.
		system.ClearAllPainted();
		var byWall = ClutterSpray.Paint( system, Boxes( 20f ), new ClutterStamp( new Vector3( 500, 0, 0 ), 256f, Normal: Vector3.Up ), 8 );
		var near = system.Storage.GetInstances( Model.Cube.ResourcePath );
		Assert.IsTrue( byWall > 50, $"placed {byWall}" );
		Assert.IsTrue( near.All( x => MathF.Abs( x.Position.z ) < 0.1f && x.Position.x <= 600f ), "only on the floor inside: " + string.Join( ", ", near.Where( x => MathF.Abs( x.Position.z ) >= 0.1f || x.Position.x > 600f ).Take( 5 ).Select( x => x.Position ) ) );
	}

	/// <summary>
	/// A floor under a bridge (or a table) gets clutter where the brush is under it, and the bridge's top where it isn't
	/// covered stays bare.
	/// </summary>
	[TestMethod]
	public void StampUnderABridgePaintsTheGroundUnderIt()
	{
		Box( "ground", new Vector3( 0, 0, -8 ), new Vector3( 2000, 2000, 16 ) );
		Box( "bridge", new Vector3( 0, 0, 100 ), new Vector3( 2000, 200, 16 ) );
		var system = System();

		var placed = ClutterSpray.Paint( system, Boxes( 20f ), new ClutterStamp( Vector3.Zero, 256f, Normal: Vector3.Up ), 4 );
		var instances = system.Storage.GetInstances( Model.Cube.ResourcePath );
		Assert.IsTrue( placed > 100, $"placed {placed}" );
		Assert.IsTrue( instances.All( x => MathF.Abs( x.Position.z ) < 0.1f ), "every instance is on the ground" );
		Assert.IsTrue( instances.Count( x => MathF.Abs( x.Position.y ) < 90f ) > 10, "some are under the bridge" );
	}

	/// <summary>
	/// On a 30 degree slope the ground rises above the brush's centre on one side and falls below it on the other; the
	/// whole circle is painted, on the slope.
	/// </summary>
	[TestMethod]
	public void StampOnASlopePaintsBothSides()
	{
		var slope = Box( "slope", Vector3.Zero, new Vector3( 4000, 4000, 16 ) );
		slope.WorldRotation = Rotation.FromPitch( 30 );
		var normal = slope.WorldRotation.Up;
		var center = normal * 8f;
		var system = System();

		var placed = ClutterSpray.Paint( system, Boxes( 20f ), new ClutterStamp( center, 256f, Normal: normal ), 7 );
		var instances = system.Storage.GetInstances( Model.Cube.ResourcePath );
		Assert.IsTrue( placed > 100, $"placed {placed}" );
		Assert.IsTrue( instances.All( x => MathF.Abs( Vector3.Dot( x.Position - center, normal ) ) < 0.1f ), "every instance is on the slope" );
		Assert.IsTrue( instances.Count( x => x.Position.z > center.z + 50f ) > 20 && instances.Count( x => x.Position.z < center.z - 50f ) > 20, "both sides painted" );
	}

	/// <summary>
	/// A brush on the ceiling paints its underside, and what isn't aligned to the surface hangs from it (stands along
	/// world down); aligned clutter hangs the same way.
	/// </summary>
	[TestMethod]
	public void StampOnACeilingPaintsItsUndersideHanging()
	{
		Room();
		var system = System();

		foreach ( var align in new[] { false, true } )
		{
			system.ClearAllPainted();
			var stamp = new ClutterStamp( new Vector3( -100, 200, 160 ), 200f, Normal: Vector3.Down );
			var placed = ClutterSpray.Paint( system, Boxes( 20f, align ), stamp, 2 );
			var instances = system.Storage.GetInstances( Model.Cube.ResourcePath );
			Assert.IsTrue( placed > 60, $"align {align}: placed {placed}" );
			Assert.IsTrue( instances.All( x => MathF.Abs( x.Position.z - 160f ) < 0.1f ), $"align {align}: every instance is on the ceiling" );
			Assert.IsTrue( instances.All( x => new Vector2( x.Position.x + 100, x.Position.y - 200 ).Length <= 200f ), $"align {align}: inside the brush" );
			Assert.IsTrue( instances.All( x => x.Rotation.Up.z < -0.999f ), $"align {align}: hanging" );
		}
	}

	/// <summary>
	/// A brush on a wall paints the wall's face within the circle across the wall, with clutter sticking out of it (along
	/// the wall's normal), whether it's aligned to the surface or not; a stamp near the floor doesn't spill onto the floor,
	/// and constant density works across the wall too.
	/// </summary>
	[TestMethod]
	public void StampOnAWallPaintsItsFace()
	{
		Room();
		var system = System();
		var center = new Vector3( 600, 100, 80 );

		foreach ( var align in new[] { false, true } )
		{
			system.ClearAllPainted();
			var stamp = new ClutterStamp( center, 120f, Normal: Vector3.Backward );
			var definition = Boxes( 20f, align );
			var placed = ClutterSpray.Paint( system, definition, stamp, 3 );
			var instances = system.Storage.GetInstances( Model.Cube.ResourcePath );
			Assert.IsTrue( placed > 30, $"align {align}: placed {placed}" );
			Assert.IsTrue( instances.All( x => MathF.Abs( x.Position.x - 600f ) < 0.1f ), $"align {align}: every instance is on the wall: " + string.Join( ", ", instances.Where( x => MathF.Abs( x.Position.x - 600f ) >= 0.1f ).Take( 5 ).Select( x => x.Position ) ) );
			Assert.IsTrue( instances.All( x => new Vector2( x.Position.y - center.y, x.Position.z - center.z ).Length <= 120f ), $"align {align}: inside the brush" );
			Assert.IsTrue( instances.All( x => x.Rotation.Up.x < -0.999f ), $"align {align}: sticking out of the wall" );

			// Spread over the circle on the wall, not squashed into a line.
			Assert.IsTrue( instances.Any( x => x.Position.z > center.z + 60f ) && instances.Any( x => x.Position.z < center.z - 60f ), $"align {align}: spread up and down the wall" );
			Assert.IsTrue( instances.Any( x => x.Position.y > center.y + 60f ) && instances.Any( x => x.Position.y < center.y - 60f ), $"align {align}: spread along the wall" );

			var again = ClutterSpray.Paint( system, definition, stamp, 5 );
			Assert.IsTrue( again < 0.1f * placed, $"align {align}: a second stamp on the same spot added {again} to {placed}" );
		}

		// Near the floor, the part of the circle below the floor finds nothing; none of it lands on the floor.
		system.ClearAllPainted();
		ClutterSpray.Paint( system, Boxes( 20f ), new ClutterStamp( new Vector3( 600, 100, 40 ), 120f, Normal: Vector3.Backward ), 6 );
		var low = system.Storage.GetInstances( Model.Cube.ResourcePath );
		Assert.IsTrue( low.Count > 10 );
		Assert.IsTrue( low.All( x => MathF.Abs( x.Position.x - 600f ) < 0.1f && x.Position.z >= 0f ), "only on the wall above the floor" );
	}

	static string Prop( int id, string name, Vector3 origin, bool sprayed ) => $$"""
		"CMapEntity" { "name" "string" "{{name}}" "origin" "vector3" "{{origin.x}} {{origin.y}} {{origin.z}}" "angles" "qangle" "0 30 0" "scales" "vector3" "1 1 1" "nodeID" "int" "{{id}}"
			"isProceduralEntity" "bool" "{{(sprayed ? 1 : 0)}}" "hitNormal" "vector3" "0 0 1"
			"entity_properties" "EditGameClassProps" { "classname" "string" "prop_static" "model" "string" "models/dev/box.vmdl" }
			"children" "element_array" [ ]
		}
		""";

	/// <summary>
	/// A prop Hammer's spray placed (<c>isProceduralEntity</c>) imports as a painted clutter object, keeping its model and
	/// placement; a hand-placed one doesn't. Reproject then treats the sprayed one as painted clutter: with no ground under
	/// it, it goes, and the hand-placed one stays.
	/// </summary>
	[TestMethod]
	public void SprayedHammerPropsImportAsPaintedClutter()
	{
		var entities = string.Join( ", ", Prop( 10, "sprayed", new Vector3( 0, 0, 0 ), true ), Prop( 11, "placed", new Vector3( 500, 0, 0 ), false ) );
		var text = $$"""
			<!-- dmx encoding keyvalues2 4 format vmap 29 -->
			"CMapRootElement" { "id" "elementid" "{{Guid.NewGuid()}}" "isprefab" "bool" "0"
				"world" "CMapWorld" { "id" "elementid" "{{Guid.NewGuid()}}" "name" "string" "world" "origin" "vector3" "0 0 0" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "1"
					"children" "element_array" [ {{entities}} ]
				}
			}
			""";

		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var previous = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		if ( Directory.Exists( Path.Combine( game, "core" ) ) ) content.Mount( new LocalFileSystem( Path.Combine( game, "core" ) ) );
		Editor.FileSystem.Content ??= content;
		var folder = Directory.CreateTempSubdirectory( "sprayvmap" );
		try
		{
			var file = Path.Combine( folder.FullName, "spray.vmap" );
			File.WriteAllText( file, text );
			using var import = new Editor.VmapImport.MapSceneImporter.InMemoryImport( file, folder.FullName );
			using var scope = import.Scene.Push();

			var props = import.Scene.GetAllObjects( false ).Where( x => x.Components.Get<Prop>( true ) is not null ).OrderBy( x => x.WorldPosition.x ).ToArray();
			Assert.AreEqual( 2, props.Length, string.Join( ", ", props.Select( x => $"{x.Name} {x.WorldPosition}" ) ) );
			var (sprayed, placed) = (props[0], props[1]);
			Assert.AreEqual( new Vector3( 500, 0, 0 ), placed.WorldPosition );
			Assert.IsTrue( sprayed.Tags.Has( "clutter_painted", false ) );
			Assert.IsFalse( placed.Tags.Has( "clutter_painted" ) );
			Assert.AreEqual( Model.Cube.ResourcePath, sprayed.Components.Get<Prop>( true ).Model?.ResourcePath );
			Assert.IsTrue( sprayed.WorldRotation.Distance( Rotation.FromYaw( 30 ) ) < 0.01f );

			var system = import.Scene.GetSystem<ClutterGridSystem>();
			Assert.AreEqual( new ClutterReprojectResult( 0, 1, 0 ), ClutterSpray.Reproject( system ) );
			Assert.IsTrue( placed.IsValid() );
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			folder.Delete( true );
		}
	}
}
