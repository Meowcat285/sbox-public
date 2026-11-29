using Editor;
using SceneTests;
using System;
using System.Collections.Generic;
using System.Linq;
using static Editor.TilePainting;

namespace EditorTests;

/// <summary>
/// Tile sets on mesh faces (<see cref="TilePainting"/>) without a scene: what lies across each side of a face, which
/// tile fits and which way it turns, how weights share out the picks, and how a tile is fitted to its face. The scene
/// side (placed objects, undo, saving) is TilePaintingSceneTests (Integration).
/// </summary>
[TestClass]
[DoNotParallelize]
public class TilePaintingTests : SceneTest
{
	/// <summary>
	/// A floor of <paramref name="width"/> by <paramref name="height"/> quads of <paramref name="size"/> units at z 0,
	/// facing up. Face index y * width + x.
	/// </summary>
	internal static PolygonMesh Grid( int width, int height, float size = 1 )
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices( Enumerable.Range( 0, (width + 1) * (height + 1) )
			.Select( i => new Vector3( i % (width + 1) * size, i / (width + 1) * size, 0 ) ).ToArray() );
		for ( int y = 0; y < height; y++ )
			for ( int x = 0; x < width; x++ )
			{
				int a = y * (width + 1) + x;
				mesh.AddFace( v[a], v[a + 1], v[a + width + 2], v[a + width + 1] );
			}
		return mesh;
	}

	static TileSet.Tile Tile( string name, TileSet.EdgeRule forward, TileSet.EdgeRule left, TileSet.EdgeRule back, TileSet.EdgeRule right, float weight = 1 ) => new()
	{
		Name = name,
		Forward = forward,
		Left = left,
		Back = back,
		Right = right,
		Weight = weight,
	};

	static int SideFacing( FaceQuad quad, Vector3 direction ) =>
		Enumerable.Range( 0, 4 ).OrderByDescending( side => quad.Outward( side ).Dot( direction ) ).First();

	/// <summary>
	/// Two floor quads with a face dropping away at x 0 (round the outside of a box) and a wall rising at x 2: the
	/// first quad's sides read convex, flat and open; the second's concave where the wall stands.
	/// </summary>
	[TestMethod]
	public void EdgesReadOpenFlatConvexConcave()
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices(
			new( 0, 0, 0 ), new( 1, 0, 0 ), new( 2, 0, 0 ),
			new( 0, 1, 0 ), new( 1, 1, 0 ), new( 2, 1, 0 ),
			new( 0, 0, -1 ), new( 0, 1, -1 ), new( 2, 0, 1 ), new( 2, 1, 1 ) );
		var first = mesh.AddFace( v[0], v[1], v[4], v[3] );
		var second = mesh.AddFace( v[1], v[2], v[5], v[4] );
		mesh.AddFace( v[0], v[3], v[7], v[6] );
		mesh.AddFace( v[5], v[2], v[8], v[9] );

		var a = GetQuad( mesh, first.Index );
		var edges = ClassifyEdges( mesh, a, 45, null );
		Assert.AreEqual( EdgeKind.Convex, edges[SideFacing( a, Vector3.Backward )].Kind );
		Assert.AreEqual( EdgeKind.Flat, edges[SideFacing( a, Vector3.Forward )].Kind );
		Assert.AreEqual( EdgeKind.Open, edges[SideFacing( a, Vector3.Left )].Kind );
		Assert.AreEqual( EdgeKind.Open, edges[SideFacing( a, Vector3.Right )].Kind );
		Assert.AreEqual( 0, a.Normal.Distance( Vector3.Up ), 1e-4f );

		var b = GetQuad( mesh, second.Index );
		edges = ClassifyEdges( mesh, b, 45, null );
		Assert.AreEqual( EdgeKind.Concave, edges[SideFacing( b, Vector3.Forward )].Kind );
		Assert.AreEqual( EdgeKind.Flat, edges[SideFacing( b, Vector3.Backward )].Kind );

		// Past the flat angle a bend counts as flat.
		edges = ClassifyEdges( mesh, b, 90, null );
		Assert.AreEqual( EdgeKind.Flat, edges[SideFacing( b, Vector3.Forward )].Kind );
	}

	/// <summary>
	/// The corners run counter-clockwise round the normal whichever way the face was wound, so sides and outward
	/// directions agree.
	/// </summary>
	[TestMethod]
	public void QuadCornersRunCounterClockwise()
	{
		var mesh = Grid( 1, 1 );
		var quad = GetQuad( mesh, 0 );
		for ( int side = 0; side < 4; side++ )
		{
			var outward = quad.Outward( side );
			var middle = (quad.Corners[side] + quad.Corners[(side + 1) & 3]) * 0.5f;
			Assert.IsTrue( (middle - quad.Center).Dot( outward ) > 0, $"side {side} points inward" );
		}
		Assert.AreEqual( 1, quad.Extent( 0 ), 1e-4f );
		Assert.AreEqual( 1, quad.Extent( 1 ), 1e-4f );
	}

	/// <summary>
	/// A 4 by 3 floor painted with a set of middle, edge and corner tiles: inner faces take the middle tile, faces on
	/// the rim take the edge tile with its +X (the border rule) facing out, and corners take the corner tile with its
	/// border sides facing out.
	/// </summary>
	[TestMethod]
	public void BorderTilesTurnToFaceOut()
	{
		const int W = 4, H = 3;
		var mesh = Grid( W, H, 64 );
		var set = new TileSet
		{
			Tiles =
			[
				Tile( "Middle", TileSet.EdgeRule.Inside, TileSet.EdgeRule.Inside, TileSet.EdgeRule.Inside, TileSet.EdgeRule.Inside ),
				Tile( "Edge", TileSet.EdgeRule.Border, TileSet.EdgeRule.Inside, TileSet.EdgeRule.Inside, TileSet.EdgeRule.Inside ),
				Tile( "Corner", TileSet.EdgeRule.Border, TileSet.EdgeRule.Border, TileSet.EdgeRule.Inside, TileSet.EdgeRule.Inside ),
			]
		};

		for ( int y = 0; y < H; y++ )
			for ( int x = 0; x < W; x++ )
			{
				int index = y * W + x;
				var placement = Solve( mesh, set, new MeshTiles.Face { Index = index, Seed = index }, _ => true );
				var outward = new Vector3( x == 0 ? -1 : x == W - 1 ? 1 : 0, y == 0 ? -1 : y == H - 1 ? 1 : 0, 0 );
				int borders = (outward.x != 0 ? 1 : 0) + (outward.y != 0 ? 1 : 0);
				Assert.AreEqual( borders, placement.Tile, $"face {x},{y}" );
				var forward = placement.Transform.Rotation.Forward;
				var left = placement.Transform.Rotation.Left;
				Assert.AreEqual( 0, placement.Transform.Rotation.Up.Distance( Vector3.Up ), 1e-3f );
				if ( borders == 1 ) Assert.AreEqual( 0, forward.Distance( outward ), 1e-3f, $"edge {x},{y} faces {forward}" );
				if ( borders == 2 ) Assert.AreEqual( 0, (forward + left).Distance( outward ), 1e-3f, $"corner {x},{y} faces {forward} and {left}" );
			}
	}

	/// <summary>
	/// Faces not painted with the set count as the border; faces painted with it count as inside, so a painted strip
	/// in the middle of a bigger mesh gets edge tiles along its sides.
	/// </summary>
	[TestMethod]
	public void UnpaintedNeighboursAreBorders()
	{
		var mesh = Grid( 3, 1 );
		var set = new TileSet
		{
			Tiles =
			[
				Tile( "Inside", TileSet.EdgeRule.Inside, TileSet.EdgeRule.Any, TileSet.EdgeRule.Any, TileSet.EdgeRule.Any ),
				Tile( "Alone", TileSet.EdgeRule.Border, TileSet.EdgeRule.Border, TileSet.EdgeRule.Border, TileSet.EdgeRule.Border ),
			]
		};
		// Only the middle face is painted: its flat neighbours are borders as much as the open sides.
		var placement = Solve( mesh, set, new MeshTiles.Face { Index = 1 }, other => other == 1 );
		Assert.AreEqual( 1, placement.Tile );
		// With its right-hand neighbour painted too, the inside tile can face it.
		placement = Solve( mesh, set, new MeshTiles.Face { Index = 1 }, other => other is 1 or 2 );
		Assert.AreEqual( 0, placement.Tile );
		Assert.AreEqual( 0, placement.Transform.Rotation.Forward.Distance( Vector3.Forward ), 1e-3f );
	}

	/// <summary>
	/// Where nothing fits, the face takes no tile; a tile chosen by hand goes down anyway.
	/// </summary>
	[TestMethod]
	public void NothingFitsUnlessChosenByHand()
	{
		var mesh = Grid( 1, 1 );
		var set = new TileSet { Tiles = [Tile( "Needs walls", TileSet.EdgeRule.Concave, TileSet.EdgeRule.Any, TileSet.EdgeRule.Any, TileSet.EdgeRule.Any )] };
		Assert.AreEqual( -1, Solve( mesh, set, new MeshTiles.Face(), null ).Tile );
		Assert.AreEqual( 0, Solve( mesh, set, new MeshTiles.Face { Tile = 0 }, null ).Tile );
		Assert.AreEqual( -1, Solve( mesh, new TileSet(), new MeshTiles.Face(), null ).Tile );
		Assert.AreEqual( -1, Solve( mesh, null, new MeshTiles.Face(), null ).Tile );
	}

	/// <summary>
	/// Tiles are picked in proportion to their weights, and so are a tile's variants (a weighted random group), with
	/// an empty variant leaving the face bare. Zero weights never come up.
	/// </summary>
	[TestMethod]
	public void WeightsShareOutPicks()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var prefab = new GameObject( scene, true, "Prefab" );
		var mesh = Grid( 1, 1 );
		var any = TileSet.EdgeRule.Any;
		var heavy = Tile( "Heavy", any, any, any, any, 3 );
		heavy.Variants = [new() { Prefab = prefab, Weight = 1 }, new() { Prefab = prefab, Weight = 2 }, new() { Prefab = null, Weight = 1 }, new() { Prefab = prefab, Weight = 0 }];
		var set = new TileSet { Tiles = [heavy, Tile( "Light", any, any, any, any, 1 ), Tile( "Never", any, any, any, any, 0 )] };

		const int Runs = 8000;
		var tiles = new int[3];
		var variants = new int[4];
		int bare = 0;
		for ( int seed = 0; seed < Runs; seed++ )
		{
			var placement = Solve( mesh, set, new MeshTiles.Face { Seed = seed }, null );
			tiles[placement.Tile]++;
			if ( placement.Tile != 0 ) continue;
			if ( placement.Variant < 0 ) bare++;
			else variants[placement.Variant]++;
		}
		Assert.AreEqual( 0.75f, tiles[0] / (float)Runs, 0.03f );
		Assert.AreEqual( 0, tiles[2] );
		Assert.AreEqual( 0, variants[3] );
		float heavyCount = tiles[0];
		Assert.AreEqual( 0.25f, variants[0] / heavyCount, 0.03f );
		Assert.AreEqual( 0.5f, variants[1] / heavyCount, 0.03f );
		Assert.AreEqual( 0.25f, bare / heavyCount, 0.03f );

		// A variant chosen by hand is kept.
		Assert.AreEqual( 1, Solve( mesh, set, new MeshTiles.Face { Tile = 0, Variant = 1 }, null ).Variant );
	}

	/// <summary>
	/// The same seed places the same tile the same way; turning a face by a quarter turn turns a tile that fits every
	/// way, and random rotation spreads a square tile over all four turns.
	/// </summary>
	[TestMethod]
	public void SeedsRepeatAndTurnsApply()
	{
		var mesh = Grid( 1, 1, 64 );
		var any = TileSet.EdgeRule.Any;
		var set = new TileSet { Tiles = [Tile( "A", any, any, any, any ), Tile( "B", any, any, any, any )] };
		var face = new MeshTiles.Face { Seed = 1234 };
		var first = Solve( mesh, set, face, null );
		Assert.AreEqual( first, Solve( mesh, set, face, null ) );

		var turned = Solve( mesh, set, new MeshTiles.Face { Seed = 1234, Rotation = 1 }, null );
		Assert.AreEqual( first.Tile, turned.Tile );
		Assert.AreEqual( (first.Rotation + 1) & 3, turned.Rotation );
		Assert.AreEqual( 0, (first.Transform.Rotation * Rotation.FromYaw( 90 )).Forward.Distance( turned.Transform.Rotation.Forward ), 1e-3f );

		set.Tiles[0].RandomRotation = set.Tiles[1].RandomRotation = true;
		var seen = new HashSet<int>();
		for ( int seed = 0; seed < 64; seed++ ) seen.Add( Solve( mesh, set, new MeshTiles.Face { Seed = seed }, null ).Rotation );
		Assert.AreEqual( 4, seen.Count );
	}

	/// <summary>
	/// A tile is centred on its face and, fitting to faces, scaled from its base size to the face's along its own X and
	/// Y. An oblong tile placed at its own size lies along the face's long side.
	/// </summary>
	[TestMethod]
	public void TilesFitTheirFace()
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices( new( 0, 0, 0 ), new( 256, 0, 0 ), new( 256, 128, 0 ), new( 0, 128, 0 ) );
		mesh.AddFace( v[0], v[1], v[2], v[3] );
		var any = TileSet.EdgeRule.Any;
		var square = Tile( "Square", any, any, any, any );
		square.BaseSize = 128;
		var set = new TileSet { Tiles = [square] };

		var placement = Solve( mesh, set, new MeshTiles.Face(), null );
		var transform = placement.Transform;
		Assert.AreEqual( 0, transform.Position.Distance( new Vector3( 128, 64, 0 ) ), 1e-3f );
		bool alongX = MathF.Abs( transform.Rotation.Forward.x ) > 0.99f;
		Assert.AreEqual( 0, transform.Scale.Distance( alongX ? new Vector3( 2, 1, 1 ) : new Vector3( 1, 2, 1 ) ), 1e-3f );

		square.FitToFace = false;
		Assert.AreEqual( Vector3.One, Solve( mesh, set, new MeshTiles.Face(), null ).Transform.Scale );

		// A 128 by 256 tile (long along its Y) at its own size turns its Y along the face's 256-unit X.
		square.BaseSize = new Vector2( 128, 256 );
		for ( int rotation = 0; rotation < 4; rotation++ )
		{
			var oblong = Solve( mesh, set, new MeshTiles.Face { Rotation = rotation }, null );
			Assert.IsTrue( MathF.Abs( oblong.Transform.Rotation.Left.x ) > 0.99f, $"rotation {rotation}: left {oblong.Transform.Rotation.Left}" );
		}
	}

	/// <summary>
	/// An aligned tile keeps its +Y towards its world direction on a wall, whichever way the face is turned and with
	/// random rotation on; the mesh's own rotation counts.
	/// </summary>
	[TestMethod]
	public void AlignedTilesKeepTheirDirection()
	{
		// A wall facing -X, 64 wide (y) and 128 tall (z).
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices( new( 0, 0, 0 ), new( 0, 0, 128 ), new( 0, 64, 128 ), new( 0, 64, 0 ) );
		mesh.AddFace( v[0], v[1], v[2], v[3] );
		var any = TileSet.EdgeRule.Any;
		var ladder = Tile( "Ladder", any, any, any, any );
		ladder.Align = TileSet.Alignment.Up;
		ladder.RandomRotation = true;
		var set = new TileSet { Tiles = [ladder] };
		Assert.AreEqual( 0, GetQuad( mesh, 0 ).Normal.Distance( Vector3.Backward ), 1e-4f );
		for ( int rotation = 0; rotation < 4; rotation++ )
			for ( int seed = 0; seed < 8; seed++ )
			{
				var placement = Solve( mesh, set, new MeshTiles.Face { Seed = seed, Rotation = rotation }, null );
				Assert.AreEqual( 0, placement.Transform.Rotation.Left.Distance( Vector3.Up ), 1e-3f, $"rotation {rotation} seed {seed}" );
			}

		// Rolled a quarter turn by its object, the wall's mesh-space Y is world up, and the ladder follows the world.
		var rolled = Rotation.FromRoll( 90 );
		var turned = Solve( mesh, set, new MeshTiles.Face(), null, rolled );
		Assert.AreEqual( 0, (rolled * turned.Transform.Rotation).Left.Distance( Vector3.Up ), 1e-3f );
		ladder.Align = TileSet.Alignment.Y;
		var sideways = Solve( mesh, set, new MeshTiles.Face(), null );
		Assert.AreEqual( 0, sideways.Transform.Rotation.Left.Distance( Vector3.Left ), 1e-3f );
	}

	/// <summary>
	/// Faces with more than four corners use their four sharpest; triangles take no tile.
	/// </summary>
	[TestMethod]
	public void FacesUseTheirFourSharpestCorners()
	{
		var mesh = new PolygonMesh();
		// A square with an extra point halfway along one side.
		var v = mesh.AddVertices( new( 0, 0, 0 ), new( 1, 0, 0 ), new( 2, 0, 0 ), new( 2, 2, 0 ), new( 0, 2, 0 ), new( 5, 5, 0 ), new( 6, 5, 0 ), new( 5, 6, 0 ) );
		mesh.AddFace( v[0], v[1], v[2], v[3], v[4] );
		mesh.AddFace( v[5], v[6], v[7] );
		var quad = GetQuad( mesh, 0 );
		Assert.IsNotNull( quad );
		Assert.AreEqual( 0, quad.Center.Distance( new Vector3( 1, 1, 0 ) ), 1e-4f );
		CollectionAssert.DoesNotContain( quad.Corners, new Vector3( 1, 0, 0 ) );
		Assert.IsNull( GetQuad( mesh, 1 ) );
	}

	/// <summary>
	/// Tiles that need an option only go on faces that chose it; a face that chose nothing has each option's first
	/// value, <c>~</c> needs anything but a value, and <c>*</c> takes any.
	/// </summary>
	[TestMethod]
	public void OptionsPickTiles()
	{
		var mesh = Grid( 1, 1 );
		var any = TileSet.EdgeRule.Any;
		var frame = Tile( "Frame", any, any, any, any );
		frame.Needs = new() { ["Style"] = "Frame", ["Light"] = "*" };
		var plain = Tile( "Plain", any, any, any, any );
		plain.Needs = new() { ["style"] = "~Frame" };
		var set = new TileSet
		{
			Tiles = [frame, plain],
			Options = [new() { Name = "Style", Values = ["Standard", "Frame"] }, new() { Name = "Light", Values = ["On", "Off"] }],
		};
		for ( int seed = 0; seed < 20; seed++ )
		{
			Assert.AreEqual( 1, Solve( mesh, set, new MeshTiles.Face { Seed = seed }, null ).Tile );
			Assert.AreEqual( 0, Solve( mesh, set, new MeshTiles.Face { Seed = seed, Options = new() { ["STYLE"] = "frame", ["Light"] = "Off" } }, null ).Tile );
			Assert.AreEqual( 1, Solve( mesh, set, new MeshTiles.Face { Seed = seed, Options = new() { ["Style"] = "Standard" } }, null ).Tile );
		}
		// An option the set doesn't list has no value, so nothing that needs one fits.
		set.Options.Clear();
		frame.Needs = new() { ["Style"] = "Frame" };
		plain.Needs = new() { ["Style"] = "Standard" };
		Assert.AreEqual( -1, Solve( mesh, set, new MeshTiles.Face(), null ).Tile );
	}

	[TestMethod]
	public void PickWeightedSkipsZeroAndNegative()
	{
		var random = new Random( 1 );
		Assert.AreEqual( -1, PickWeighted( random, 0, _ => 1 ) );
		Assert.AreEqual( -1, PickWeighted( random, 3, _ => 0 ) );
		for ( int i = 0; i < 100; i++ ) Assert.AreEqual( 2, PickWeighted( random, 4, x => x == 2 ? 1 : -x ) );
	}
}
