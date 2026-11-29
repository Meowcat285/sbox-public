namespace Sandbox;

/// <summary>
/// Tile sets painted onto this object's mesh faces. The scene editor's Tiles tool paints them and places the picked
/// tiles under a child object; this keeps what was painted so they can be painted, rerolled and rebuilt later.
/// Nothing here runs in game: the placed tiles are ordinary objects.
/// </summary>
[Title( "Mesh Tiles" ), Category( "Mesh" ), Icon( "grid_view" )]
public sealed class MeshTiles : Component
{
	/// <summary>
	/// One painted face.
	/// </summary>
	public sealed class Face
	{
		/// <summary>The face's index in the mesh.</summary>
		[Property] public int Index { get; set; }

		/// <summary>Which of <see cref="Sets"/> the face is painted with.</summary>
		[Property] public int Set { get; set; }

		/// <summary>Picks the tile, variant and random turn. Rerolling changes it.</summary>
		[Property] public int Seed { get; set; }

		/// <summary>Quarter turns added to the face's own orientation.</summary>
		[Property] public int Rotation { get; set; }

		/// <summary>A tile chosen by hand, by its index in the set; -1 picks one by the edge rules.</summary>
		[Property] public int Tile { get; set; } = -1;

		/// <summary>A variant chosen by hand; -1 picks one by weight.</summary>
		[Property] public int Variant { get; set; } = -1;

		/// <summary>The face's choices for its set's options, by name. Options not chosen take their first value.</summary>
		[Property] public Dictionary<string, string> Options { get; set; } = [];
	}

	/// <summary>
	/// The tile sets the faces use.
	/// </summary>
	[Property] public List<TileSet> Sets { get; set; } = [];

	/// <summary>
	/// The painted faces.
	/// </summary>
	[Property] public List<Face> Faces { get; set; } = [];

	/// <summary>
	/// Hide the painted mesh itself in game, leaving only its tiles, as Hammer's tile meshes do. Its collision stays.
	/// </summary>
	[Property] public bool HideMesh { get; set; } = true;

	/// <summary>
	/// The child object the placed tiles live under.
	/// </summary>
	[Property] public GameObject Container { get; set; }
}
