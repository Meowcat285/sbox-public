using Editor;
using Sandbox.Internal;
using System;
using System.Linq;

namespace SceneTests;

/// <summary>
/// Tile sets painted onto a mesh component in an editor scene (<see cref="TilePainting"/>, the Tiles tool's edits):
/// painted faces get linked prefab instances under the mesh's "Tiles" child, neighbours change tile as the painted
/// area grows and shrinks, a stroke is one undo step, and the painted faces save with the scene and rebuild the same.
/// The mesh-only cases are TilePaintingTests (Engine).
/// </summary>
[TestClass]
[DoNotParallelize]
public class TilePaintingSceneTests
{
	const string PrefabPath = "tiletests/floor_piece.prefab";
	const string SetPath = "tiletests/floor.tileset";

	Scene _scene;
	EditingSession _session;
	TypeLibrary _previousTypeLibrary;
	IDisposable _sceneScope;
	IDisposable _undoSounds;
	IDisposable _prefab;
	GameObject _piece;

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
		_prefab = Helpers.RegisterPrefabFromJson( PrefabPath, $$"""
		{
			"__guid": "{{Guid.NewGuid()}}",
			"__version": 2,
			"Flags": 0,
			"Name": "Floor Piece",
			"Enabled": true,
			"Components": [],
			"Children": [ { "__guid": "{{Guid.NewGuid()}}", "__version": 2, "Flags": 0, "Name": "Plank", "Position": "0,0,4", "Enabled": true, "Components": [], "Children": [] } ]
		}
		""" );
		_piece = SceneUtility.GetPrefabScene( ResourceLibrary.Get<PrefabFile>( PrefabPath ) );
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
		_prefab?.Dispose();
		Game.TypeLibrary = _previousTypeLibrary;
	}

	/// <summary>
	/// A row of <paramref name="count"/> 64-unit floor quads on a mesh component at x 100.
	/// </summary>
	MeshComponent Floor( int count )
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices( Enumerable.Range( 0, (count + 1) * 2 ).Select( i => new Vector3( i % (count + 1) * 64, i / (count + 1) * 64, 0 ) ).ToArray() );
		for ( int x = 0; x < count; x++ ) mesh.AddFace( v[x], v[x + 1], v[x + count + 2], v[x + count + 1] );
		var go = new GameObject( _scene, true, "Floor" ) { WorldPosition = new Vector3( 100, 0, 0 ) };
		var component = go.Components.Create<MeshComponent>();
		component.Collision = MeshComponent.CollisionType.None;
		component.Mesh = mesh;
		return component;
	}

	TileSet.Tile Tile( string name, TileSet.EdgeRule rule ) => new()
	{
		Name = name,
		BaseSize = 64,
		Forward = rule,
		Left = TileSet.EdgeRule.Any,
		Back = TileSet.EdgeRule.Any,
		Right = TileSet.EdgeRule.Any,
		Variants = [new() { Prefab = _piece }],
	};

	static string[] Placed( MeshTiles tiles ) => tiles.Container.Children.Select( x => x.Name ).Order().ToArray();

	/// <summary>
	/// Painting three faces places three linked instances of the tile's prefab, one on each face's centre and named for
	/// it, and hides the mesh in game. Erasing one takes its tile away and leaves the others.
	/// </summary>
	[TestMethod]
	public void PaintPlacesPrefabInstances()
	{
		var floor = Floor( 3 );
		var set = new TileSet { Tiles = [Tile( "Plain", TileSet.EdgeRule.Any )] };
		var tiles = floor.Components.Create<MeshTiles>();
		TilePainting.Paint( tiles, set, [0, 1, 2], new Random( 1 ) );

		CollectionAssert.AreEqual( new[] { "0: Plain", "1: Plain", "2: Plain" }, Placed( tiles ) );
		Assert.AreEqual( floor.GameObject, tiles.Container.Parent );
		Assert.IsTrue( floor.HideInGame );
		foreach ( var placed in tiles.Container.Children )
		{
			Assert.IsTrue( placed.IsPrefabInstanceRoot, placed.Name );
			int face = TilePainting.FaceOf( placed );
			Assert.AreEqual( 0, placed.WorldPosition.Distance( new Vector3( 100 + 32 + face * 64, 32, 0 ) ), 1e-3f, placed.Name );
			Assert.AreEqual( 0, placed.WorldScale.Distance( Vector3.One ), 1e-3f );
			Assert.AreEqual( 4, placed.Children.Single().WorldPosition.z, 1e-3f );
		}

		TilePainting.Erase( tiles, [1] );
		CollectionAssert.AreEqual( new[] { "0: Plain", "2: Plain" }, Placed( tiles ) );
		Assert.AreEqual( 2, tiles.Faces.Count );

		// Painting a face again with the same set keeps its seed; rerolling picks a new one.
		int seed = tiles.Faces[0].Seed;
		TilePainting.Paint( tiles, set, [0], new Random( 2 ) );
		Assert.AreEqual( seed, tiles.Faces[0].Seed );
		TilePainting.Reroll( tiles, [0], new Random( 3 ) );
		Assert.AreNotEqual( seed, tiles.Faces[0].Seed );
		CollectionAssert.AreEqual( new[] { "0: Plain", "2: Plain" }, Placed( tiles ) );
	}

	/// <summary>
	/// A face's tile follows its neighbours: alone it takes the tile for the edge of the painted area; painting the face
	/// next to it gives it the joined tile, facing that face; erasing that face again puts the edge tile back.
	/// </summary>
	[TestMethod]
	public void NeighboursChangeTileAsTheAreaGrows()
	{
		var floor = Floor( 3 );
		var alone = Tile( "Alone", TileSet.EdgeRule.Border );
		alone.Left = alone.Back = alone.Right = TileSet.EdgeRule.Border;
		var set = new TileSet { Tiles = [alone, Tile( "Joined", TileSet.EdgeRule.Inside )] };
		var tiles = floor.Components.Create<MeshTiles>();

		TilePainting.Paint( tiles, set, [1], new Random( 1 ) );
		CollectionAssert.AreEqual( new[] { "1: Alone" }, Placed( tiles ) );

		TilePainting.Paint( tiles, set, [2], new Random( 1 ) );
		CollectionAssert.AreEqual( new[] { "1: Joined", "2: Joined" }, Placed( tiles ) );
		var joined = tiles.Container.Children.Single( x => x.Name == "1: Joined" );
		Assert.AreEqual( 0, joined.WorldRotation.Forward.Distance( Vector3.Forward ), 1e-3f );

		TilePainting.Erase( tiles, [2] );
		CollectionAssert.AreEqual( new[] { "1: Alone" }, Placed( tiles ) );
	}

	/// <summary>
	/// A paint stroke in the tool's undo scope (the mesh object and its children) is one undo step: undo takes the
	/// tiles and the painted faces away, redo puts them back.
	/// </summary>
	[TestMethod]
	public void PaintIsOneUndoStep()
	{
		var floor = Floor( 2 );
		var id = floor.GameObject.Id;
		var set = new TileSet { Tiles = [Tile( "Plain", TileSet.EdgeRule.Any )] };
		using ( _session.UndoScope( "Paint Tiles" ).WithGameObjectChanges( floor.GameObject, GameObjectUndoFlags.All ).Push() )
		{
			var tiles = floor.Components.GetOrCreate<MeshTiles>();
			TilePainting.Paint( tiles, set, [0], new Random( 1 ) );
			TilePainting.Paint( tiles, set, [1], new Random( 1 ) );
		}

		Assert.IsTrue( _session.UndoSystem.Undo() );
		var restored = _scene.Directory.FindByGuid( id );
		Assert.IsNull( restored.Components.Get<MeshTiles>() );
		Assert.IsFalse( restored.Children.Any( x => x.Name == "Tiles" && x.Children.Count > 0 ) );

		Assert.IsTrue( _session.UndoSystem.Redo() );
		restored = _scene.Directory.FindByGuid( id );
		var redone = restored.Components.Get<MeshTiles>();
		Assert.AreEqual( 2, redone.Faces.Count );
		CollectionAssert.AreEqual( new[] { "0: Plain", "1: Plain" }, Placed( redone ) );
	}

	/// <summary>
	/// The painted faces, their set and their seeds save with the object; after loading, a rebuild places the same tiles
	/// in the same places, and the placed tiles themselves load as they were saved.
	/// </summary>
	[TestMethod]
	public void PaintedFacesSaveAndRebuildTheSame()
	{
		var set = new TileSet { Tiles = [Tile( "Alone", TileSet.EdgeRule.Border ), Tile( "Joined", TileSet.EdgeRule.Inside )] };
		set.Tiles[0].RandomRotation = set.Tiles[1].RandomRotation = true;
		set.RegisterWeakResourceId( SetPath );
		set.Register( SetPath );
		try
		{
			var floor = Floor( 3 );
			var tiles = floor.Components.Create<MeshTiles>();
			TilePainting.Paint( tiles, set, [0, 1, 2], new Random( 7 ) );
			TilePainting.Rotate( tiles, [1], 1 );
			var before = tiles.Container.Children.ToDictionary( x => x.Name, x => x.WorldTransform );
			var json = floor.GameObject.Serialize();

			var scene = Scene.CreateEditorScene();
			scene.WantsSystemScene = false;
			try
			{
				using var scope = scene.Push();
				var loaded = scene.CreateObject();
				loaded.Deserialize( json );
				var loadedTiles = loaded.Components.Get<MeshTiles>();
				Assert.AreEqual( set, loadedTiles.Sets.Single() );
				Assert.AreEqual( 3, loadedTiles.Faces.Count );
				Assert.AreEqual( 1, loadedTiles.Faces.Single( x => x.Index == 1 ).Rotation );
				Assert.AreEqual( loadedTiles.Container, loaded.Children.Single( x => x.Name == "Tiles" ) );
				CollectionAssert.AreEquivalent( before.Keys.ToArray(), Placed( loadedTiles ) );

				TilePainting.Rebuild( loadedTiles );
				CollectionAssert.AreEquivalent( before.Keys.ToArray(), Placed( loadedTiles ) );
				foreach ( var placed in loadedTiles.Container.Children )
				{
					Assert.AreEqual( 0, placed.WorldPosition.Distance( before[placed.Name].Position ), 1e-3f, placed.Name );
					Assert.AreEqual( 0, placed.WorldRotation.Forward.Distance( before[placed.Name].Rotation.Forward ), 1e-3f, placed.Name );
				}
			}
			finally
			{
				scene.Destroy();
			}
		}
		finally
		{
			Game.Resources.Unregister( set );
		}
	}
}
