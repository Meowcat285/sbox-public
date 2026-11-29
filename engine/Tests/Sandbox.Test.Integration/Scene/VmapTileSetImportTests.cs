using Editor;
using Editor.VmapImport;
using Sandbox.Internal;
using System;
using System.IO;
using System.Linq;

namespace SceneTests;

/// <summary>
/// The .vmap importer turns each Hammer tile set into a <see cref="TileSet"/> with a prefab per tile, keeping base
/// sizes, weights, the connectivity and convexity edge rules and the whole-tile options, so the Tiles tool can paint
/// with the repo's tile sets. Checked on the ladder set, then painted onto a strip of faces.
/// </summary>
[TestClass]
[DoNotParallelize]
public class VmapTileSetImportTests
{
	const string Ladder = "core/maps/tilesets/ladder_tileset_01a.vmap";

	/// <param name="file">A map, relative to the game folder or full.</param>
	static void WithImport( string file, Action<MapSceneImporter.InMemoryImport> check )
	{
		ThreadSafe.MarkMainThread();
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var previous = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( game, root ) ) );
		Editor.FileSystem.Content ??= content;
		var assets = Directory.CreateTempSubdirectory( "tilesetimport" );
		try
		{
			using var import = new MapSceneImporter.InMemoryImport( Path.Combine( game, file ), assets.FullName );
			foreach ( var warning in import.Warnings ) Console.WriteLine( warning );
			check( import );
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			assets.Delete( true );
		}
	}

	static TileSet.Tile TileById( TileSet set, int id ) => set.Tiles.Single( x => x.Name == $"Tile {id}" );

	/// <summary>
	/// The ladder set's five tiles come across with Hammer's 24 by 16 base, their edges (Hammer's edge 0 is the tile's
	/// -Y side) and the Top Style option a tile asks for; each tile's prefab holds its pieces around its own origin.
	/// </summary>
	[TestMethod]
	public void LadderTileSetConverts()
	{
		WithImport( Ladder, import =>
		{
			var set = import.TileSets.Values.Single();
			Assert.AreEqual( 5, set.Tiles.Count );
			Assert.AreEqual( 45, set.FlatAngle );
			CollectionAssert.AreEqual( new[] { "Curve", "Standard", "Curve No Collision" }, set.Options.Single( x => x.Name == "Top Style" ).Values );
			CollectionAssert.AreEqual( new[] { "no", "short", "long" }, set.Options.Single( x => x.Name == "Support Style" ).Values );

			// Hammer: edges 0 to 3 = flat, open, flat, open.
			var middle = TileById( set, 19 );
			Assert.AreEqual( new Vector2( 24, 16 ), middle.BaseSize );
			Assert.AreEqual( TileSet.EdgeRule.Flat, middle.Right );
			Assert.AreEqual( TileSet.EdgeRule.Open, middle.Forward );
			Assert.AreEqual( TileSet.EdgeRule.Flat, middle.Left );
			Assert.AreEqual( TileSet.EdgeRule.Open, middle.Back );
			Assert.AreEqual( 0, middle.Needs.Count );
			Assert.AreEqual( "Standard", TileById( set, 22 ).Needs["Top Style"] );
			Assert.AreEqual( "Curve No Collision", TileById( set, 133 ).Needs["Top Style"] );

			foreach ( var tile in set.Tiles )
			{
				var prefab = tile.Variants.Single().Prefab;
				Assert.IsNotNull( prefab, tile.Name );
				var meshes = prefab.Components.GetAll<MeshComponent>( FindMode.EverythingInSelfAndDescendants ).ToArray();
				Assert.IsTrue( meshes.Length > 0, $"{tile.Name} has no meshes" );
				var bounds = BBox.FromBoxes( meshes.Select( x => x.Mesh.CalculateBounds( x.WorldTransform ) ) );
				Console.WriteLine( $"{tile.Name}: {meshes.Length} meshes, bounds {bounds.Mins} to {bounds.Maxs}" );
				Assert.IsTrue( bounds.Center.WithZ( 0 ).Length < 32, $"{tile.Name} is centred at {bounds.Center}" );
			}
		} );
	}

	/// <summary>
	/// All 17 tile set maps in the repo convert: 611 tiles in all, each with its prefab.
	/// </summary>
	[TestMethod]
	public void EveryRepoTileSetConverts()
	{
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var files = Directory.GetFiles( Path.Combine( game, "core/maps/tilesets" ), "*.vmap" ).Order( StringComparer.Ordinal ).ToArray();
		Assert.AreEqual( 17, files.Length );
		int tiles = 0, empty = 0;
		foreach ( var file in files )
		{
			WithImport( Path.GetRelativePath( game, file ), import =>
			{
				var set = import.TileSets.Values.Single();
				tiles += set.Tiles.Count;
				foreach ( var tile in set.Tiles )
				{
					var prefab = tile.Variants.Single().Prefab;
					Assert.IsNotNull( prefab, $"{file}: {tile.Name}" );
					if ( !prefab.Children.Any() ) empty++;
				}
				Console.WriteLine( $"{Path.GetFileName( file )}: {set.Tiles.Count} tiles, {set.Options.Count} options" );
			} );
		}
		Console.WriteLine( $"{tiles} tiles, {empty} empty" );
		Assert.AreEqual( 611, tiles );
	}

	/// <summary>
	/// Painting the converted ladder up a wall of three 24 by 16 faces: the bottom, middle and top tiles go where
	/// Hammer's rules put them, all upright, never the Standard-style top (tile 22) while Top Style is left at Curve.
	/// Painted again with Top Style Standard, the top may take it.
	/// </summary>
	[TestMethod]
	public void ConvertedLadderPaints()
	{
		WithImport( Ladder, import =>
		{
			var set = import.TileSets.Values.Single();
			using var scope = import.Scene.Push();
			var mesh = new PolygonMesh();
			// A wall facing -X, three 24-wide, 16-tall faces stacked up it, bottom first.
			var v = mesh.AddVertices( Enumerable.Range( 0, 8 ).Select( i => new Vector3( 0, i % 2 * 24, i / 2 * 16 ) ).ToArray() );
			for ( int z = 0; z < 3; z++ ) mesh.AddFace( v[z * 2], v[z * 2 + 2], v[z * 2 + 3], v[z * 2 + 1] );
			var go = new GameObject( import.Scene, true, "Ladder" );
			var component = go.Components.Create<MeshComponent>();
			component.Collision = MeshComponent.CollisionType.None;
			component.Mesh = mesh;
			var tiles = go.Components.Create<MeshTiles>();

			TilePainting.Paint( tiles, set, [0, 1, 2], new Random( 5 ) );
			var placed = tiles.Container.Children.ToDictionary( TilePainting.FaceOf, x => x.Name[(x.Name.IndexOf( ':' ) + 2)..] );
			Console.WriteLine( string.Join( ", ", placed.Select( x => $"{x.Key}: {x.Value}" ) ) );
			Assert.AreEqual( 3, placed.Count );
			// Hammer's ladder: 20 is the bottom (flat above), 19 the middle, 21 the top (flat below), all kept upright.
			CollectionAssert.AreEqual( new[] { "Tile 20", "Tile 19", "Tile 21" }, new[] { placed[0], placed[1], placed[2] } );
			Assert.IsTrue( tiles.Container.Children.All( x => x.IsPrefabInstanceRoot ) );
			foreach ( var tile in tiles.Container.Children )
				Assert.AreEqual( 0, tile.WorldRotation.Left.Distance( Vector3.Up ), 1e-3f, $"{tile.Name} +Y is {tile.WorldRotation.Left}" );

			var standard = new System.Collections.Generic.Dictionary<string, string> { ["Top Style"] = "Standard" };
			TilePainting.Paint( tiles, set, [0, 1, 2], new Random( 5 ), standard );
			placed = tiles.Container.Children.ToDictionary( TilePainting.FaceOf, x => x.Name[(x.Name.IndexOf( ':' ) + 2)..] );
			Console.WriteLine( string.Join( ", ", placed.Select( x => $"{x.Key}: {x.Value}" ) ) );
			Assert.AreEqual( "Tile 20", placed[0] );
			Assert.AreEqual( "Tile 19", placed[1] );
			CollectionAssert.Contains( new[] { "Tile 21", "Tile 22" }, placed[2] );
		} );
	}

	/// <summary>
	/// A Hammer tile mesh (one wall face with the ladder's top tile) keeps its painting: the mesh stays whole, hidden in
	/// game without collision as Hammer drops it, with a <see cref="MeshTiles"/> naming the converted ladder set and the
	/// tile Hammer placed, and Hammer's placement under its Tiles child. A rebuild places that tile again, upright, and
	/// erasing takes it away.
	/// </summary>
	[TestMethod]
	public void TileMeshKeepsItsPainting()
	{
		var wall = SurfaceOverlayTests.QuadMesh( "CMapTileMesh", "ladder", [new( 0, 0, 0 ), new( 0, 0, 16 ), new( 0, 24, 16 ), new( 0, 24, 0 )],
			[Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero], "materials/dev/reflectivity_30.vmat", """
			"tileSetMapNames" "string_array" [ "maps/tilesets/ladder_tileset_01a.vmap" ]
			"tileMeshData" "CMapTileMeshData" { "faceIds" "int_array" [ "0" ] "tileSetAssignments" "int_array" [ "0" ] "tileConfiguration" "int_array" [ "2", "21", "-1" ] }
			""" );
		var text = $$"""
			<!-- dmx encoding keyvalues2 4 format vmap 29 -->
			"CMapRootElement" { "id" "elementid" "{{Guid.NewGuid()}}" "isprefab" "bool" "0"
				"world" "CMapWorld" { "id" "elementid" "{{Guid.NewGuid()}}" "name" "string" "world" "origin" "vector3" "0 0 0" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "1"
					"children" "element_array" [ {{wall}} ]
				}
			}
			""";
		var folder = Directory.CreateTempSubdirectory( "tilemeshvmap" );
		try
		{
			var file = Path.Combine( folder.FullName, "tilemesh.vmap" );
			File.WriteAllText( file, text );
			WithImport( file, import =>
			{
				using var scope = import.Scene.Push();
				var tiles = import.Scene.Components.GetAll<MeshTiles>( FindMode.EverythingInSelfAndDescendants ).Single();
				var mesh = tiles.GameObject.Components.Get<MeshComponent>( FindMode.EverythingInSelf );
				Assert.AreEqual( 1, mesh.Mesh.FaceHandles.Count() );
				Assert.IsTrue( mesh.HideInGame );
				Assert.AreEqual( MeshComponent.CollisionType.None, mesh.Collision );
				var set = tiles.Sets.Single();
				Assert.AreSame( set, import.TileSets.Values.Single() );
				var face = tiles.Faces.Single();
				Assert.AreEqual( 0, face.Index );
				Assert.AreEqual( "Tile 21", set.Tiles[face.Tile].Name );
				var hammer = tiles.Container.Children.Single();
				Assert.AreEqual( "0: Tile 21", hammer.Name );
				Assert.AreEqual( 0, hammer.WorldRotation.Left.Distance( Vector3.Up ), 1e-3f );

				TilePainting.Rebuild( tiles );
				var rebuilt = tiles.Container.Children.Single();
				Assert.AreEqual( "0: Tile 21", rebuilt.Name );
				Assert.IsTrue( rebuilt.IsPrefabInstanceRoot );
				Assert.AreEqual( 0, rebuilt.WorldPosition.Distance( new Vector3( 0, 12, 8 ) ), 1e-3f );
				Assert.AreEqual( 0, rebuilt.WorldRotation.Left.Distance( Vector3.Up ), 1e-3f );

				TilePainting.Erase( tiles, [0] );
				Assert.AreEqual( 0, tiles.Container.Children.Count );
			} );
		}
		finally
		{
			folder.Delete( true );
		}
	}
}
