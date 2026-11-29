namespace Sandbox;

/// <summary>
/// Tiles to paint onto a mesh's faces with the scene editor's Tiles tool. Each painted face takes one tile whose
/// edge rules fit the faces around it, picked at random by weight, then one of that tile's variants, also by weight.
/// </summary>
[AssetType( Name = "Tile Set", Extension = "tileset", Category = "World" )]
public sealed class TileSet : GameResource
{
	/// <summary>
	/// What a tile needs from the face on one of its sides.
	/// </summary>
	public enum EdgeRule
	{
		/// <summary>Anything.</summary>
		Any,
		/// <summary>No face on the other side: the mesh ends here.</summary>
		Open,
		/// <summary>Another face on the other side, at any angle.</summary>
		Closed,
		/// <summary>A face bending by less than <see cref="FlatAngle"/>.</summary>
		Flat,
		/// <summary>A face bending away, as round the outside of a box.</summary>
		Convex,
		/// <summary>A face bending up towards this one, as a wall rising from a floor.</summary>
		Concave,
		/// <summary>The edge of the painted area: no face, or a face not painted with this set.</summary>
		Border,
		/// <summary>A face painted with this set.</summary>
		Inside,
	}

	/// <summary>
	/// A world direction a tile's +Y keeps to, whichever way its face's texture runs.
	/// </summary>
	public enum Alignment
	{
		/// <summary>Turn by the face's own orientation and the edge rules.</summary>
		None,
		/// <summary>+Y along world X.</summary>
		X,
		/// <summary>+Y along world Y.</summary>
		Y,
		/// <summary>+Y up, as for ladders and fences on walls.</summary>
		Up,
	}

	/// <summary>
	/// One prefab a tile can place, and how often.
	/// </summary>
	public sealed class Variant
	{
		/// <summary>
		/// The prefab placed, authored with its base centred on the origin in the XY plane, X forward and Z out of the face.
		/// Empty places nothing, for a chance of a gap.
		/// </summary>
		[Property] public GameObject Prefab { get; set; }

		/// <summary>
		/// How often this variant is picked against the tile's others.
		/// </summary>
		[Property, Range( 0, 10 )] public float Weight { get; set; } = 1;
	}

	/// <summary>
	/// A choice a mapper makes per face, such as a style, which tiles can ask for.
	/// </summary>
	public sealed class Option
	{
		[Property] public string Name { get; set; }

		/// <summary>
		/// The values it can take. A face that hasn't chosen one has the first.
		/// </summary>
		[Property] public List<string> Values { get; set; } = [];
	}

	/// <summary>
	/// A piece faces can take: its size, the edges it fits, and the prefabs it places.
	/// </summary>
	public sealed class Tile
	{
		[Property] public string Name { get; set; }

		/// <summary>
		/// How often this tile is picked against the other tiles that fit a face.
		/// </summary>
		[Property, Range( 0, 10 )] public float Weight { get; set; } = 1;

		/// <summary>
		/// The face size the prefabs are authored for, along the tile's X and Y.
		/// </summary>
		[Property] public Vector2 BaseSize { get; set; } = 128;

		/// <summary>
		/// Scale each placement so its base size matches the face's. Off places it at its own size.
		/// </summary>
		[Property] public bool FitToFace { get; set; } = true;

		/// <summary>
		/// Turn each placement by a random quarter turn among those that fit, as for floors. Off keeps the face's
		/// own orientation (its texture's U axis) unless only another turn fits.
		/// </summary>
		[Property] public bool RandomRotation { get; set; }

		/// <summary>
		/// Only try the tile in the turn with its +Y nearest this world direction, as Hammer's align to axis.
		/// </summary>
		[Property] public Alignment Align { get; set; }

		/// <summary>The rule for the side the tile's +X faces.</summary>
		[Property, Group( "Edges" )] public EdgeRule Forward { get; set; }
		/// <summary>The rule for the side the tile's +Y faces.</summary>
		[Property, Group( "Edges" )] public EdgeRule Left { get; set; }
		/// <summary>The rule for the side the tile's -X faces.</summary>
		[Property, Group( "Edges" )] public EdgeRule Back { get; set; }
		/// <summary>The rule for the side the tile's -Y faces.</summary>
		[Property, Group( "Edges" )] public EdgeRule Right { get; set; }

		/// <summary>
		/// The options this tile needs on its face, by name: the value it needs, <c>*</c> for any, or <c>~value</c> for
		/// anything but that.
		/// </summary>
		[Property] public Dictionary<string, string> Needs { get; set; } = [];

		/// <summary>
		/// The prefabs this tile places, one picked per face by weight.
		/// </summary>
		[Property] public List<Variant> Variants { get; set; } = [];

		/// <summary>
		/// The rule for side 0 to 3, counter-clockwise from <see cref="Forward"/>.
		/// </summary>
		public EdgeRule GetEdge( int side ) => (side & 3) switch
		{
			0 => Forward,
			1 => Left,
			2 => Back,
			_ => Right,
		};
	}

	/// <summary>
	/// The tiles faces pick from.
	/// </summary>
	[Property] public List<Tile> Tiles { get; set; } = [];

	/// <summary>
	/// The choices faces make, which tiles can ask for with <see cref="Tile.Needs"/>.
	/// </summary>
	[Property] public List<Option> Options { get; set; } = [];

	/// <summary>
	/// Faces that bend by less than this, in degrees, count as flat; beyond it an edge is convex or concave.
	/// </summary>
	[Property, Range( 0, 90 )] public float FlatAngle { get; set; } = 45;

	protected override Bitmap CreateAssetTypeIcon( int width, int height )
	{
		return CreateSimpleAssetTypeIcon( "grid_view", width, height );
	}
}
