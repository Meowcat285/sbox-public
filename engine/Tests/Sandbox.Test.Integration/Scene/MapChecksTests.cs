using Editor;
using Editor.MapCheck;
using Sandbox.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;

namespace SceneTests;

/// <summary>
/// A component with the reference properties the map checks look at.
/// </summary>
public class MapCheckReferenceComponent : Component
{
	[Property] public GameObject Target { get; set; }
	[Property] public Component Other { get; set; }
	[Property] public List<GameObject> Targets { get; set; } = new();
	[Property] public Model Model { get; set; }
}

/// <summary>
/// The scene editor's map checks (Map Problems dock): each check finds what it should, leaves alone what it shouldn't,
/// and its fix puts the problem right as one undo step.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MapChecksTests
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

	List<MapProblem> Run( IReadOnlyList<JsonObject> saved = null ) => MapChecks.Run( _scene, saved );

	List<MapProblem> Of( MapProblemKind kind, IReadOnlyList<JsonObject> saved = null ) => Run( saved ).Where( x => x.Kind == kind ).ToList();

	GameObject Spawn( Vector3 position )
	{
		var go = new GameObject( _scene, true, "Spawn" ) { WorldPosition = position };
		go.Components.Create<SpawnPoint>();
		return go;
	}

	GameObject Mesh( string name, Vector3 position, float size = 32 )
	{
		var mesh = new PolygonMesh();
		mesh.AddFace(
			mesh.AddVertex( new Vector3( 0, 0, 0 ) ),
			mesh.AddVertex( new Vector3( size, 0, 0 ) ),
			mesh.AddVertex( new Vector3( 0, size, 0 ) ) );
		var go = new GameObject( _scene, true, name ) { WorldPosition = position };
		var component = go.Components.Create<MeshComponent>();
		component.Collision = MeshComponent.CollisionType.None;
		component.Mesh = mesh;
		return go;
	}

	void Fix( params MapProblem[] problems )
	{
		Assert.AreEqual( problems.Length, MapChecks.ApplyFixes( _session, problems, "Fix" ) );
		_scene.ProcessDeletes();
	}

	void Undo()
	{
		Assert.IsTrue( _session.UndoSystem.Undo() );
		_scene.ProcessDeletes();
	}

	/// <summary>
	/// Hammer's "no player start": a scene with no enabled spawn point. A disabled one doesn't count.
	/// </summary>
	[TestMethod]
	public void NoSpawnPoint()
	{
		Assert.AreEqual( 1, Of( MapProblemKind.NoSpawnPoint ).Count );

		var spawn = Spawn( Vector3.Zero );
		spawn.Enabled = false;
		Assert.AreEqual( 1, Of( MapProblemKind.NoSpawnPoint ).Count );

		spawn.Enabled = true;
		Assert.AreEqual( 0, Of( MapProblemKind.NoSpawnPoint ).Count );
	}

	/// <summary>
	/// Spawn points close enough to put players inside each other.
	/// </summary>
	[TestMethod]
	public void OverlappingSpawnPoints()
	{
		Spawn( Vector3.Zero );
		Spawn( new Vector3( 200, 0, 0 ) );
		Assert.AreEqual( 0, Of( MapProblemKind.OverlappingSpawnPoints ).Count );

		Spawn( new Vector3( 10, 0, 0 ) );
		Assert.AreEqual( 1, Of( MapProblemKind.OverlappingSpawnPoints ).Count );
	}

	/// <summary>
	/// Hammer's "missing entity class": a component whose type doesn't exist loads as a MissingComponent. Fix removes it,
	/// and undo brings it back with its data.
	/// </summary>
	[TestMethod]
	public void MissingComponent()
	{
		Spawn( Vector3.Zero );
		var go = new GameObject( _scene, true, "Holder" );
		var json = go.Serialize();
		json["Components"] = new JsonArray( new JsonObject { ["__type"] = "NoSuchComponentType", ["__guid"] = Guid.NewGuid().ToString(), ["Value"] = 5 } );
		go.Deserialize( json );

		var problems = Of( MapProblemKind.MissingComponent );
		Assert.AreEqual( 1, problems.Count );
		Assert.AreEqual( "NoSuchComponentType", problems[0].Message );
		Assert.AreSame( go, problems[0].GameObject );

		Fix( problems[0] );
		Assert.AreEqual( 0, go.Components.GetAll<global::Sandbox.MissingComponent>( FindMode.EverythingInSelf ).Count() );
		Assert.AreEqual( 0, Of( MapProblemKind.MissingComponent ).Count );

		Undo();
		var restored = _scene.Directory.FindByGuid( go.Id ).Components.GetAll<global::Sandbox.MissingComponent>( FindMode.EverythingInSelf ).Single();
		Assert.AreEqual( 5, (int)restored.GetJson()["Value"] );
	}

	/// <summary>
	/// A prefab instance whose prefab file is gone loads as a disabled stub flagged with an error.
	/// </summary>
	[TestMethod]
	public void MissingPrefab()
	{
		var go = new GameObject( _scene, true, "Instance" );
		var json = go.Serialize();
		json["__Prefab"] = "prefabs/map_checks_no_such.prefab";
		json["__PrefabInstancePatch"] = new JsonObject();
		go.Deserialize( json );

		var problem = Of( MapProblemKind.MissingPrefab ).Single();
		Assert.AreSame( go, problem.GameObject );
		StringAssert.Contains( problem.Message, "map_checks_no_such.prefab" );
		Assert.IsFalse( problem.CanFix );
	}

	/// <summary>
	/// Hammer's "missing target": a property still holding an object or component that was deleted. Fix clears it (or
	/// takes it out of a list), as one undo step.
	/// </summary>
	[TestMethod]
	public void BrokenReference()
	{
		var target = new GameObject( _scene, true, "Target" );
		var other = new GameObject( _scene, true, "Other" ).Components.Create<SpawnPoint>();
		var kept = new GameObject( _scene, true, "Kept" );
		var holder = new GameObject( _scene, true, "Holder" ).Components.Create<MapCheckReferenceComponent>();
		holder.Target = target;
		holder.Other = other;
		holder.Targets = [kept, target];
		Assert.AreEqual( 0, Of( MapProblemKind.BrokenReference ).Count );

		target.Destroy();
		other.Destroy();
		_scene.ProcessDeletes();

		var problems = Of( MapProblemKind.BrokenReference );
		Assert.AreEqual( 3, problems.Count, string.Join( "\n", problems ) );
		Assert.IsTrue( problems.All( x => x.Component == holder && x.CanFix ) );

		Fix( problems.ToArray() );
		Assert.IsNull( holder.Target );
		Assert.IsNull( holder.Other );
		CollectionAssert.AreEqual( new[] { kept }, holder.Targets );
		Assert.AreEqual( 0, Of( MapProblemKind.BrokenReference ).Count );
	}

	/// <summary>
	/// What loading hides: a saved reference to an id that isn't in the scene loads as nothing. Once the property holds
	/// something again it isn't reported.
	/// </summary>
	[TestMethod]
	public void SavedBrokenReference()
	{
		var holder = new GameObject( _scene, true, "Holder" ).Components.Create<MapCheckReferenceComponent>();
		var saved = new List<JsonObject> { holder.GameObject.Serialize() };
		var component = saved[0]["Components"].AsArray().OfType<JsonObject>().Single( x => x["__type"]?.ToString()?.Contains( nameof( MapCheckReferenceComponent ) ) == true );
		component["Target"] = new JsonObject { ["_type"] = "gameobject", ["go"] = Guid.NewGuid().ToString() };

		var problem = Of( MapProblemKind.SavedBrokenReference, saved ).Single();
		Assert.AreSame( holder, problem.Component );
		StringAssert.Contains( problem.Message, "Target" );

		holder.Target = new GameObject( _scene, true, "New target" );
		Assert.AreEqual( 0, Of( MapProblemKind.SavedBrokenReference, saved ).Count );
	}

	/// <summary>
	/// Hammer's "duplicate node id", in the saved scene: two objects or components with one id.
	/// </summary>
	[TestMethod]
	public void DuplicateSavedId()
	{
		var a = new GameObject( _scene, true, "A" );
		var b = new GameObject( _scene, true, "B" );
		var saved = new List<JsonObject> { a.Serialize(), b.Serialize() };
		Assert.AreEqual( 0, Of( MapProblemKind.DuplicateSavedId, saved ).Count );

		saved[1]["__guid"] = a.Id.ToString();
		var problem = Of( MapProblemKind.DuplicateSavedId, saved ).Single();
		StringAssert.Contains( problem.Message, a.Id.ToString() );
	}

	/// <summary>
	/// A model that can't be loaded is a missing resource; one that loads isn't.
	/// </summary>
	[TestMethod]
	public void MissingResource()
	{
		var holder = new GameObject( _scene, true, "Holder" ).Components.Create<MapCheckReferenceComponent>();
		holder.Model = Model.Load( "models/dev/box.vmdl" );
		Assert.AreEqual( 0, Of( MapProblemKind.MissingResource ).Count );

		holder.Model = Model.Load( "models/map_checks/no_such_model.vmdl" );
		var problem = Of( MapProblemKind.MissingResource ).Single();
		StringAssert.Contains( problem.Message, "no_such_model" );
	}

	/// <summary>
	/// Hammer's "invalid texture": mesh faces whose material can't be loaded, counted per material.
	/// </summary>
	[TestMethod]
	public void MissingMeshMaterial()
	{
		var go = Mesh( "Mesh", Vector3.Zero );
		var mesh = go.Components.Get<MeshComponent>().Mesh;
		mesh.SetFaceMaterial( mesh.FaceHandles.Single(), Material.Load( "materials/default/white.vmat" ) );
		Assert.AreEqual( 0, Of( MapProblemKind.MissingMeshMaterial ).Count );

		mesh.SetFaceMaterial( mesh.FaceHandles.Single(), Material.Load( "materials/map_checks/no_such.vmat" ) );
		var problem = Of( MapProblemKind.MissingMeshMaterial ).Single();
		StringAssert.Contains( problem.Message, "1 face" );
		StringAssert.Contains( problem.Message, "no_such" );
	}

	/// <summary>
	/// Zero scale and infinite or not-a-number transforms; the fix resets only the broken parts.
	/// </summary>
	[TestMethod]
	public void BadTransform()
	{
		var flat = new GameObject( _scene, true, "Flat" ) { LocalScale = new Vector3( 2, 0, 1 ), LocalPosition = new Vector3( 8, 0, 0 ) };
		var nan = new GameObject( _scene, true, "Infinite" ) { LocalPosition = new Vector3( float.PositiveInfinity, 0, 0 ), LocalScale = new Vector3( 3, 3, 3 ) };

		var problems = Of( MapProblemKind.BadTransform );
		Assert.AreEqual( 2, problems.Count );
		Fix( problems.ToArray() );

		Assert.AreEqual( new Vector3( 2, 1, 1 ), flat.LocalScale );
		Assert.AreEqual( new Vector3( 8, 0, 0 ), flat.LocalPosition );
		Assert.AreEqual( Vector3.Zero, nan.LocalPosition );
		Assert.AreEqual( new Vector3( 3, 3, 3 ), nan.LocalScale );
		Assert.AreEqual( 0, Of( MapProblemKind.BadTransform ).Count );

		Undo();
		Assert.AreEqual( new Vector3( 2, 0, 1 ), flat.LocalScale );
	}

	/// <summary>
	/// The same mesh twice in the same place is a duplicate; moved, it isn't. Fix deletes the copy.
	/// </summary>
	[TestMethod]
	public void DuplicateObject()
	{
		Mesh( "First", new Vector3( 64, 0, 0 ) );
		var copy = Mesh( "Copy", new Vector3( 64, 0, 0 ) );
		var moved = Mesh( "Moved", new Vector3( 128, 0, 0 ) );
		Mesh( "Bigger", new Vector3( 64, 0, 0 ), 64 );

		var problem = Of( MapProblemKind.DuplicateObject ).Single();
		Assert.AreSame( copy, problem.GameObject );

		Fix( problem );
		Assert.IsFalse( copy.IsValid() );
		Assert.IsTrue( moved.IsValid() );
		Assert.AreEqual( 0, Of( MapProblemKind.DuplicateObject ).Count );

		Undo();
		Assert.AreEqual( 1, Of( MapProblemKind.DuplicateObject ).Count );
	}

	/// <summary>
	/// Hammer's "object off grid", for level geometry: a mesh whose origin is off the 1/8 grid (float noise aside). Fix
	/// snaps it. Objects without a mesh aren't checked.
	/// </summary>
	[TestMethod]
	public void OffGrid()
	{
		Mesh( "On grid", new Vector3( 0.125f, 16, 0.005f ) );
		var off = Mesh( "Off grid", new Vector3( 0.3f, 16, 0 ) );
		new GameObject( _scene, true, "Prop" ) { WorldPosition = new Vector3( 0.3f, 0, 0 ) }.Components.Create<SpawnPoint>();

		var problem = Of( MapProblemKind.OffGrid ).Single();
		Assert.AreSame( off, problem.GameObject );

		Fix( problem );
		Assert.AreEqual( new Vector3( 0.25f, 16, 0 ), off.WorldPosition );
		Assert.AreEqual( 0, Of( MapProblemKind.OffGrid ).Count );
	}

	/// <summary>
	/// A mesh with no faces. Alone on its object, the fix deletes the object.
	/// </summary>
	[TestMethod]
	public void EmptyMesh()
	{
		var go = new GameObject( _scene, true, "Empty mesh" );
		go.Components.Create<MeshComponent>().Mesh = new PolygonMesh();

		var problem = Of( MapProblemKind.EmptyMesh ).Single();
		Fix( problem );
		Assert.IsFalse( go.IsValid() );
	}

	/// <summary>
	/// Hammer's "empty entity": an object with nothing on it and nothing under it. One that something refers to is
	/// a marker, not clutter.
	/// </summary>
	[TestMethod]
	public void EmptyObject()
	{
		var empty = new GameObject( _scene, true, "Empty" );
		var marker = new GameObject( _scene, true, "Marker" );
		new GameObject( _scene, true, "Holder" ).Components.Create<MapCheckReferenceComponent>().Target = marker;

		var problem = Of( MapProblemKind.EmptyObject ).Single();
		Assert.AreSame( empty, problem.GameObject );

		Fix( problem );
		Assert.IsFalse( empty.IsValid() );
		Assert.IsTrue( marker.IsValid() );
	}

	/// <summary>
	/// Objects past 100,000 units from the origin.
	/// </summary>
	[TestMethod]
	public void FarFromOrigin()
	{
		new GameObject( _scene, true, "Near" ) { WorldPosition = new Vector3( 50_000, 0, 0 ) }.Components.Create<SpawnPoint>();
		var far = new GameObject( _scene, true, "Far" ) { WorldPosition = new Vector3( 0, -150_000, 0 ) };
		far.Components.Create<SpawnPoint>();

		Assert.AreSame( far, Of( MapProblemKind.FarFromOrigin ).Single().GameObject );
	}

	/// <summary>
	/// Two enabled main cameras: the second is reported, and the fix makes it not the main camera.
	/// </summary>
	[TestMethod]
	public void MultipleMainCameras()
	{
		new GameObject( _scene, true, "Camera A" ).Components.Create<CameraComponent>().IsMainCamera = true;
		var b = new GameObject( _scene, true, "Camera B" ).Components.Create<CameraComponent>();
		b.IsMainCamera = true;

		var problem = Of( MapProblemKind.MultipleMainCameras ).Single();
		Assert.AreSame( b, problem.Component );
		Fix( problem );
		Assert.IsFalse( b.IsMainCamera );
	}

	/// <summary>
	/// A rigidbody with no solid collider on it or below it. A trigger doesn't count.
	/// </summary>
	[TestMethod]
	public void RigidbodyWithoutCollider()
	{
		var go = new GameObject( _scene, true, "Body" );
		go.Components.Create<Rigidbody>();
		go.Components.Create<BoxCollider>().IsTrigger = true;
		Assert.AreEqual( 1, Of( MapProblemKind.RigidbodyWithoutCollider ).Count );

		new GameObject( go, true, "Child" ).Components.Create<SphereCollider>();
		Assert.AreEqual( 0, Of( MapProblemKind.RigidbodyWithoutCollider ).Count );
	}

	/// <summary>
	/// Fix All over problems where one fix deletes what another would change: the second is skipped, not thrown.
	/// </summary>
	[TestMethod]
	public void FixAllSkipsWhatAnEarlierFixDeleted()
	{
		Mesh( "First", Vector3.Zero );
		var copy = Mesh( "Copy", Vector3.Zero );
		copy.LocalScale = new Vector3( 1, 1, 1 );
		var problems = Run().Where( x => x.CanFix ).ToList();
		Assert.IsTrue( problems.Any( x => x.Kind == MapProblemKind.DuplicateObject ) );

		var fakeChange = new MapProblem { Kind = MapProblemKind.OffGrid, GameObject = copy, Fix = () => copy.WorldPosition = Vector3.One, Changes = MapFixChanges.ChangeObject( copy ) };
		var applied = MapChecks.ApplyFixes( _session, [.. problems, fakeChange], "Fix All" );
		Assert.AreEqual( problems.Count, applied );
		_scene.ProcessDeletes();
		Assert.IsFalse( copy.IsValid() );
	}

	/// <summary>
	/// Objects the editor or engine make and never save (bones, attachments, NotSaved helpers) aren't checked.
	/// </summary>
	[TestMethod]
	public void SkipsObjectsThatAreNotSaved()
	{
		var helper = new GameObject( _scene, true, "Helper" ) { Flags = GameObjectFlags.NotSaved };
		new GameObject( helper, true, "Under helper" );
		Assert.AreEqual( 0, Of( MapProblemKind.EmptyObject ).Count );
	}
	/// <summary>
	/// The checks run over imported repo maps (the .vmap importer's scenes) without throwing, and find nothing the
	/// importer should never make: missing components, broken transforms or references.
	/// </summary>
	[TestMethod]
	[DataRow( "unittest/addons/testmap/Assets/maps/garry_map.vmap" )]
	[DataRow( "core/maps/prefabs/building_d.vmap" )]
	[DataRow( "core/maps/tilesets/catwalk_01a_tileset.vmap" )]
	[DataRow( "core/maps/prefabs/environments/environment_sunny_01.vmap" )]
	public void ImportedRepoMaps( string map )
	{
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var previous = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( game, root ) ) );
		Editor.FileSystem.Content ??= content;
		var assets = Directory.CreateTempSubdirectory( "mapchecks" );
		try
		{
			using var import = new Editor.VmapImport.MapSceneImporter.InMemoryImport( Path.Combine( game, map ), assets.FullName );
			var problems = MapChecks.Run( import.Scene );
			var objects = import.Scene.GetAllObjects( false ).Count();
			Console.WriteLine( $"{map}: {objects} objects, {problems.Count} problems" );
			foreach ( var group in problems.GroupBy( x => x.Kind ) )
				Console.WriteLine( $"  {group.Count(),5} {MapChecks.TitleOf( group.Key )}  e.g. {group.First()}" );

			var never = new[] { MapProblemKind.MissingComponent, MapProblemKind.BadTransform, MapProblemKind.BrokenReference };
			Assert.AreEqual( 0, problems.Count( x => never.Contains( x.Kind ) ), string.Join( "\n", problems.Where( x => never.Contains( x.Kind ) ) ) );
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			assets.Delete( true );
		}
	}
}
