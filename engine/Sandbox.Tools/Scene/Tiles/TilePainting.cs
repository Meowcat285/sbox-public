using HalfEdgeMesh;
using System;

namespace Editor;

/// <summary>
/// Tile sets painted onto mesh faces, as Hammer's tile meshes (<c>M/tilemesh.cpp</c>, <c>M/maptileset.cpp</c>): each
/// painted face takes a tile whose edge rules fit the faces around it, picked by weight, turned to fit, and one of
/// its variants, also by weight. The picks follow each face's seed, so a rebuild places the same tiles again.
/// The Tiles tool paints through this; it keeps the painted faces in <see cref="MeshTiles"/>.
/// </summary>
public static class TilePainting
{
	/// <summary>
	/// What lies across one side of a face.
	/// </summary>
	public enum EdgeKind
	{
		Open,
		Flat,
		Convex,
		Concave,
	}

	/// <summary>
	/// One side of a face: what lies across it, and whether that face is painted with the same set.
	/// </summary>
	public readonly record struct Edge( EdgeKind Kind, bool SameSet );

	/// <summary>
	/// A face as tiles see it, in mesh space: four corners counter-clockwise round its normal, side <c>i</c> running
	/// from corner <c>i</c> to <c>i + 1</c>, and the side its texture's U axis points out of.
	/// </summary>
	public sealed class FaceQuad
	{
		public Vector3[] Corners { get; init; }
		public Vector3 Normal { get; init; }
		public Vector3 Center { get; init; }
		public int ForwardSide { get; internal set; }

		/// <summary>The face across each side, invalid where the mesh is open.</summary>
		internal FaceHandle[] Neighbours { get; init; }

		/// <summary>The direction pointing out of the face across a side, in its plane.</summary>
		public Vector3 Outward( int side )
		{
			var a = Corners[side & 3];
			var b = Corners[(side + 1) & 3];
			return (b - a).Cross( Normal ).Normal;
		}

		/// <summary>The face's size across, between the middles of the sides <c>side</c> and <c>side + 2</c>.</summary>
		public float Extent( int side )
		{
			var a = (Corners[side & 3] + Corners[(side + 1) & 3]) * 0.5f;
			var b = (Corners[(side + 2) & 3] + Corners[(side + 3) & 3]) * 0.5f;
			return MathF.Abs( (a - b).Dot( Outward( side ) ) );
		}
	}

	/// <summary>
	/// The tile a face takes. <see cref="Tile"/> is -1 where nothing fits; <see cref="Variant"/> is -1 where the tile
	/// has no prefab to place. <see cref="Transform"/> is in mesh space.
	/// </summary>
	public readonly record struct Placement( int Face, int Tile, int Variant, int Rotation, Transform Transform );

	/// <summary>
	/// The face's four corners. Faces with more corners use their four sharpest; faces with fewer take no tile.
	/// </summary>
	public static FaceQuad GetQuad( PolygonMesh mesh, int faceIndex )
	{
		var face = mesh.FaceHandleFromIndex( faceIndex );
		if ( !face.IsValid || !mesh.GetFaceVerticesConnectedToFace( face, out var edges ) || edges.Length < 3 ) return null;
		// edges[k] ends at corner k, so the side from corner k - 1 to k is edges[k].
		var positions = new Vector3[edges.Length];
		for ( int i = 0; i < edges.Length; i++ ) positions[i] = mesh.GetVertexPosition( mesh.GetVertexConnectedToFaceVertex( edges[i] ) );
		if ( edges.Length < 4 ) return null;

		int[] corners = [0, 1, 2, 3];
		if ( edges.Length > 4 )
		{
			// Straight corners score 1, right angles 0.
			float Straightness( int i )
			{
				var before = positions[(i + edges.Length - 1) % edges.Length] - positions[i];
				var after = positions[(i + 1) % edges.Length] - positions[i];
				return -before.Normal.Dot( after.Normal );
			}
			corners = Enumerable.Range( 0, edges.Length ).OrderBy( Straightness ).Take( 4 ).Order().ToArray();
		}

		var quad = corners.Select( i => positions[i] ).ToArray();
		mesh.ComputeFaceNormal( face, out var normal );
		bool reversed = PolygonTriangulation.PolygonNormal( quad ).Dot( normal ) < 0;
		var neighbours = new FaceHandle[4];
		for ( int side = 0; side < 4; side++ )
		{
			// The longest edge between two corners decides what lies across that side.
			int from = corners[side], to = corners[(side + 1) & 3];
			HalfEdgeHandle longest = default;
			float best = -1;
			for ( int k = from + 1; ; k++ )
			{
				int index = k % edges.Length;
				var start = positions[(index + edges.Length - 1) % edges.Length];
				float length = start.Distance( positions[index] );
				if ( length > best ) { best = length; longest = edges[index]; }
				if ( index == to ) break;
			}
			neighbours[side] = longest.OppositeEdge.Face;
		}
		if ( reversed )
		{
			// Walk the other way: corner i becomes 3 - i, and side i (corner i to i + 1) becomes side 2 - i.
			Array.Reverse( quad );
			neighbours = [neighbours[2], neighbours[1], neighbours[0], neighbours[3]];
		}

		var result = new FaceQuad { Corners = quad, Normal = normal.Normal, Center = (quad[0] + quad[1] + quad[2] + quad[3]) * 0.25f, Neighbours = neighbours };
		result.ForwardSide = UAxisSide( mesh, face, edges, result );
		return result;
	}

	/// <summary>
	/// The side the face's texture U axis points out of: tiles face their +X that way unless turned.
	/// </summary>
	static int UAxisSide( PolygonMesh mesh, FaceHandle face, HalfEdgeHandle[] edges, FaceQuad quad )
	{
		// The U axis in mesh space: the least-squares direction the texture coordinate grows along.
		var axis = Vector3.Zero;
		var center = mesh.GetFaceCenter( face );
		float centerU = 0;
		foreach ( var edge in edges ) centerU += mesh.GetTextureCoord( edge ).x;
		centerU /= edges.Length;
		foreach ( var edge in edges )
		{
			var offset = mesh.GetVertexPosition( mesh.GetVertexConnectedToFaceVertex( edge ) ) - center;
			axis += offset * (mesh.GetTextureCoord( edge ).x - centerU);
		}
		axis -= quad.Normal * axis.Dot( quad.Normal );
		if ( axis.LengthSquared < 1e-8f )
		{
			// No texture coordinates: world X, or Y on faces that look along X.
			axis = MathF.Abs( quad.Normal.x ) > 0.9f ? Vector3.Left : Vector3.Forward;
			axis -= quad.Normal * axis.Dot( quad.Normal );
		}

		int best = 0;
		float bestDot = float.NegativeInfinity;
		for ( int side = 0; side < 4; side++ )
		{
			float dot = quad.Outward( side ).Dot( axis );
			if ( dot > bestDot + 1e-4f ) { bestDot = dot; best = side; }
		}
		return best;
	}

	/// <summary>
	/// What lies across each side of a face, and whether those faces are painted with the same set (<paramref name="paintedWithSet"/>).
	/// </summary>
	public static Edge[] ClassifyEdges( PolygonMesh mesh, FaceQuad quad, float flatAngle, Func<int, bool> paintedWithSet )
	{
		var result = new Edge[4];
		float threshold = MathF.Cos( flatAngle.DegreeToRadian() );
		for ( int side = 0; side < 4; side++ )
		{
			var other = quad.Neighbours[side];
			if ( !other.IsValid )
			{
				result[side] = new( EdgeKind.Open, false );
				continue;
			}
			mesh.ComputeFaceNormal( other, out var otherNormal );
			otherNormal = otherNormal.Normal;
			var kind = quad.Normal.Dot( otherNormal ) >= threshold ? EdgeKind.Flat
				: otherNormal.Dot( quad.Outward( side ) ) > 0 ? EdgeKind.Convex : EdgeKind.Concave;
			result[side] = new( kind, paintedWithSet?.Invoke( other.Index ) ?? false );
		}
		return result;
	}

	/// <summary>
	/// Whether one side fits a rule.
	/// </summary>
	public static bool Fits( TileSet.EdgeRule rule, Edge edge ) => rule switch
	{
		TileSet.EdgeRule.Any => true,
		TileSet.EdgeRule.Open => edge.Kind == EdgeKind.Open,
		TileSet.EdgeRule.Closed => edge.Kind != EdgeKind.Open,
		TileSet.EdgeRule.Flat => edge.Kind == EdgeKind.Flat,
		TileSet.EdgeRule.Convex => edge.Kind == EdgeKind.Convex,
		TileSet.EdgeRule.Concave => edge.Kind == EdgeKind.Concave,
		TileSet.EdgeRule.Border => edge.Kind == EdgeKind.Open || !edge.SameSet,
		TileSet.EdgeRule.Inside => edge.Kind != EdgeKind.Open && edge.SameSet,
		_ => false,
	};

	/// <summary>
	/// Whether a tile fits with its +X out of side <paramref name="rotation"/>: tile side <c>s</c> (counter-clockwise
	/// from +X) lies on face side <c>rotation + s</c>.
	/// </summary>
	public static bool Fits( TileSet.Tile tile, ReadOnlySpan<Edge> edges, int rotation )
	{
		for ( int side = 0; side < 4; side++ )
			if ( !Fits( tile.GetEdge( side ), edges[(rotation + side) & 3] ) ) return false;
		return true;
	}

	/// <summary>
	/// Whether a face's options give a tile what it needs. An option the face hasn't chosen has the set's first value
	/// for it; one the set doesn't list has none.
	/// </summary>
	public static bool HasNeeds( TileSet set, TileSet.Tile tile, IReadOnlyDictionary<string, string> options )
	{
		if ( tile.Needs is not { Count: > 0 } needs ) return true;
		foreach ( var (name, needed) in needs )
		{
			if ( string.IsNullOrEmpty( needed ) || needed == "*" ) continue;
			string value = null;
			if ( options is not null ) value = options.FirstOrDefault( x => string.Equals( x.Key, name, StringComparison.OrdinalIgnoreCase ) ).Value;
			if ( string.IsNullOrEmpty( value ) )
				value = set.Options?.FirstOrDefault( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) )?.Values.FirstOrDefault() ?? "";
			bool not = needed.StartsWith( '~' );
			bool same = string.Equals( not ? needed[1..] : needed, value, StringComparison.OrdinalIgnoreCase );
			if ( same == not ) return false;
		}
		return true;
	}

	/// <summary>
	/// A pick from <paramref name="count"/> weights, or -1 when none is positive.
	/// </summary>
	public static int PickWeighted( Random random, int count, Func<int, float> weight )
	{
		float total = 0;
		for ( int i = 0; i < count; i++ ) total += MathF.Max( weight( i ), 0 );
		float roll = random.NextSingle() * total;
		int last = -1;
		for ( int i = 0; i < count; i++ )
		{
			float w = MathF.Max( weight( i ), 0 );
			if ( w <= 0 ) continue;
			last = i;
			if ( roll < w ) return i;
			roll -= w;
		}
		return last;
	}

	/// <summary>
	/// Where a tile sits on a face with its +X out of side <paramref name="rotation"/>, scaled to the face when it fits to faces.
	/// </summary>
	public static Transform PlaceOnFace( FaceQuad quad, TileSet.Tile tile, int rotation )
	{
		var forward = quad.Outward( rotation );
		var scale = Vector3.One;
		if ( tile.FitToFace && tile.BaseSize.x > 0 && tile.BaseSize.y > 0 )
			scale = new Vector3( quad.Extent( rotation ) / tile.BaseSize.x, quad.Extent( rotation + 1 ) / tile.BaseSize.y, 1 );
		return new Transform( quad.Center, Rotation.LookAt( forward, quad.Normal ), scale );
	}

	/// <summary>
	/// How badly a tile's base size suits a face turned to <paramref name="rotation"/>; 0 is an exact fit.
	/// </summary>
	static float SizeMismatch( FaceQuad quad, TileSet.Tile tile, int rotation )
	{
		float x = MathF.Abs( quad.Extent( rotation ) - tile.BaseSize.x );
		float y = MathF.Abs( quad.Extent( rotation + 1 ) - tile.BaseSize.y );
		return x * y + x + y;
	}

	/// <summary>
	/// The tile, variant and turn a painted face takes, from its seed. Tiles that have what they need from the face's
	/// options are tried against its edges in each of the four turns; one is picked by weight among those that fit in any. The turn is the fitting one whose base
	/// size suits the face best, the first from the face's own orientation plus <see cref="MeshTiles.Face.Rotation"/>,
	/// or a random one among the best with <see cref="TileSet.Tile.RandomRotation"/>. An aligned tile is only tried in the
	/// turns with its +Y nearest its world direction (<paramref name="meshRotation"/> turns the mesh into the
	/// world). A tile chosen by hand is placed even where its rules don't fit.
	/// </summary>
	public static Placement Solve( PolygonMesh mesh, TileSet set, MeshTiles.Face face, Func<int, bool> paintedWithSet, Rotation? meshRotation = null )
	{
		var none = new Placement( face.Index, -1, -1, 0, Transform.Zero );
		if ( set?.Tiles is not { Count: > 0 } tiles ) return none;
		var quad = GetQuad( mesh, face.Index );
		if ( quad is null ) return none;
		var edges = ClassifyEdges( mesh, quad, set.FlatAngle, paintedWithSet );
		int start = (quad.ForwardSide + face.Rotation) & 3;
		var random = new Random( face.Seed );

		int Fitting( TileSet.Tile tile )
		{
			int mask = 0;
			for ( int r = 0; r < 4; r++ )
				if ( tile is not null && Fits( tile, edges, (start + r) & 3 ) ) mask |= 1 << r;
			return tile is null || tile.Align == TileSet.Alignment.None ? mask : mask & Aligned( tile.Align );
		}

		// The turns whose +Y (the outward of side rotation + 1) is nearest a world direction.
		int Aligned( TileSet.Alignment alignment )
		{
			var axis = alignment switch { TileSet.Alignment.X => Vector3.Forward, TileSet.Alignment.Y => Vector3.Left, _ => Vector3.Up };
			var local = (meshRotation ?? Rotation.Identity).Inverse * axis;
			float bestDot = float.NegativeInfinity;
			int aligned = 0;
			for ( int r = 0; r < 4; r++ )
			{
				float dot = quad.Outward( start + r + 1 ).Dot( local );
				if ( dot > bestDot + 1e-3f ) { bestDot = dot; aligned = 0; }
				if ( dot >= bestDot - 1e-3f ) aligned |= 1 << r;
			}
			return aligned;
		}

		int chosen = face.Tile;
		int fits;
		if ( chosen >= 0 && chosen < tiles.Count && tiles[chosen] is not null )
		{
			fits = Fitting( tiles[chosen] );
			if ( fits == 0 ) fits = tiles[chosen].Align == TileSet.Alignment.None ? 1 : Aligned( tiles[chosen].Align );
		}
		else
		{
			var masks = new int[tiles.Count];
			for ( int i = 0; i < tiles.Count; i++ ) masks[i] = tiles[i] is { } candidate && HasNeeds( set, candidate, face.Options ) ? Fitting( candidate ) : 0;
			chosen = PickWeighted( random, tiles.Count, i => masks[i] != 0 ? tiles[i].Weight : 0 );
			if ( chosen < 0 ) return none;
			fits = masks[chosen];
		}

		var tile = tiles[chosen];
		var best = new List<int>( 4 );
		float bestMismatch = float.PositiveInfinity;
		for ( int r = 0; r < 4; r++ )
		{
			if ( (fits & (1 << r)) == 0 ) continue;
			int rotation = (start + r) & 3;
			// A square tile suits every turn alike; an oblong one lies along the face's long side.
			float mismatch = tile.BaseSize.x == tile.BaseSize.y ? 0 : SizeMismatch( quad, tile, rotation );
			if ( mismatch < bestMismatch - 0.01f ) { bestMismatch = mismatch; best.Clear(); }
			if ( mismatch <= bestMismatch + 0.01f ) best.Add( rotation );
		}
		int turn = tile.RandomRotation ? best[random.Next( best.Count )] : best[0];

		int variant = face.Variant;
		var variants = tile.Variants ?? [];
		if ( variant < 0 || variant >= variants.Count )
			variant = PickWeighted( random, variants.Count, i => variants[i]?.Weight ?? 0 );
		if ( variant >= 0 && variants[variant]?.Prefab is null ) variant = -1;

		return new Placement( face.Index, chosen, variant, turn, PlaceOnFace( quad, tile, turn ) );
	}

	/// <summary>
	/// The painted face at a mesh face, or null.
	/// </summary>
	public static MeshTiles.Face Find( MeshTiles tiles, int faceIndex ) => tiles.Faces.FirstOrDefault( x => x.Index == faceIndex );

	/// <summary>
	/// The faces sharing a side with any of <paramref name="faces"/>, and those faces.
	/// </summary>
	public static HashSet<int> WithNeighbours( PolygonMesh mesh, IEnumerable<int> faces )
	{
		var result = new HashSet<int>();
		foreach ( var index in faces )
		{
			result.Add( index );
			var face = mesh.FaceHandleFromIndex( index );
			if ( !face.IsValid || !mesh.GetFaceVerticesConnectedToFace( face, out var edges ) ) continue;
			foreach ( var edge in edges )
				if ( edge.OppositeEdge.Face is { IsValid: true } other ) result.Add( other.Index );
		}
		return result;
	}

	/// <summary>
	/// Paint <paramref name="set"/> onto faces with <paramref name="options"/> chosen, each with a new seed from
	/// <paramref name="random"/>, and place their tiles and their neighbours' again. Faces already painted with the set
	/// keep their seed, and take the options.
	/// </summary>
	public static void Paint( MeshTiles tiles, TileSet set, IEnumerable<int> faces, Random random, IReadOnlyDictionary<string, string> options = null )
	{
		ArgumentNullException.ThrowIfNull( set );
		int setIndex = tiles.Sets.IndexOf( set );
		if ( setIndex < 0 ) { tiles.Sets.Add( set ); setIndex = tiles.Sets.Count - 1; }
		var changed = new List<int>();
		foreach ( var index in faces.Distinct() )
		{
			var face = Find( tiles, index );
			bool sameOptions = face is not null && SameOptions( face.Options, options );
			if ( face?.Set == setIndex && sameOptions ) continue;
			bool fresh = face is null;
			if ( fresh ) tiles.Faces.Add( face = new MeshTiles.Face { Index = index } );
			if ( fresh || face.Set != setIndex )
			{
				face.Set = setIndex;
				face.Seed = random.Next();
				face.Tile = -1;
				face.Variant = -1;
			}
			face.Options = options is null ? [] : new Dictionary<string, string>( options );
			changed.Add( index );
		}
		if ( changed.Count > 0 ) Rebuild( tiles, changed );
	}

	static bool SameOptions( IReadOnlyDictionary<string, string> a, IReadOnlyDictionary<string, string> b )
	{
		int count = b?.Count ?? 0;
		if ( (a?.Count ?? 0) != count ) return false;
		return count == 0 || b.All( x => a.TryGetValue( x.Key, out var value ) && value == x.Value );
	}

	/// <summary>
	/// Take the tiles off faces, and place their neighbours' again.
	/// </summary>
	public static void Erase( MeshTiles tiles, IEnumerable<int> faces )
	{
		var removed = faces.ToHashSet();
		if ( tiles.Faces.RemoveAll( x => removed.Contains( x.Index ) ) == 0 ) return;
		Rebuild( tiles, removed );
	}

	/// <summary>
	/// New seeds for painted faces: new tiles, variants and turns where there is a choice. Hand-picked tiles stay.
	/// </summary>
	public static void Reroll( MeshTiles tiles, IEnumerable<int> faces, Random random )
	{
		var picked = faces.ToHashSet();
		foreach ( var face in tiles.Faces.Where( x => picked.Contains( x.Index ) ) ) face.Seed = random.Next();
		RebuildOnly( tiles, picked );
	}

	/// <summary>
	/// Turn the tiles on painted faces by quarter turns. A tile that only fits one way stays that way.
	/// </summary>
	public static void Rotate( MeshTiles tiles, IEnumerable<int> faces, int quarterTurns )
	{
		var picked = faces.ToHashSet();
		foreach ( var face in tiles.Faces.Where( x => picked.Contains( x.Index ) ) ) face.Rotation = (face.Rotation + quarterTurns) & 3;
		RebuildOnly( tiles, picked );
	}

	/// <summary>
	/// Choose the tile painted faces take, by its index in their set; -1 goes back to picking by the edge rules.
	/// </summary>
	public static void SetTile( MeshTiles tiles, IEnumerable<int> faces, int tile )
	{
		var picked = faces.ToHashSet();
		foreach ( var face in tiles.Faces.Where( x => picked.Contains( x.Index ) ) ) { face.Tile = tile; face.Variant = -1; }
		RebuildOnly( tiles, picked );
	}

	/// <summary>
	/// The child object tiles are placed under, made if missing.
	/// </summary>
	public static GameObject GetContainer( MeshTiles tiles )
	{
		if ( tiles.Container.IsValid() && tiles.Container.Parent == tiles.GameObject ) return tiles.Container;
		var container = new GameObject( tiles.GameObject, true, "Tiles" ) { LocalTransform = Transform.Zero };
		tiles.Container = container;
		return container;
	}

	/// <summary>
	/// The face a placed tile belongs to, from its name ("12: Corner"), or -1.
	/// </summary>
	public static int FaceOf( GameObject placed )
	{
		var name = placed.Name;
		int colon = name.IndexOf( ':' );
		return colon > 0 && int.TryParse( name.AsSpan( 0, colon ), out var index ) ? index : -1;
	}

	/// <summary>
	/// Place the tiles of <paramref name="faces"/> and of the faces next to them again (their edges may have changed),
	/// or of every painted face when null. Hides the mesh in game when <see cref="MeshTiles.HideMesh"/> is on.
	/// </summary>
	public static void Rebuild( MeshTiles tiles, IEnumerable<int> faces = null )
	{
		var mesh = tiles.GameObject.Components.Get<MeshComponent>( FindMode.EverythingInSelf )?.Mesh;
		RebuildOnly( tiles, faces is null || mesh is null ? null : WithNeighbours( mesh, faces ) );
	}

	static void RebuildOnly( MeshTiles tiles, IReadOnlySet<int> faces )
	{
		var meshComponent = tiles.GameObject.Components.Get<MeshComponent>( FindMode.EverythingInSelf );
		var mesh = meshComponent?.Mesh;
		var container = GetContainer( tiles );
		var byFace = new Dictionary<int, MeshTiles.Face>();
		foreach ( var face in tiles.Faces ) byFace.TryAdd( face.Index, face );

		foreach ( var child in container.Children.ToArray() )
		{
			int index = FaceOf( child );
			if ( faces is null || faces.Contains( index ) ) child.DestroyImmediate();
		}
		if ( mesh is null ) return;
		if ( meshComponent.HideInGame != tiles.HideMesh && tiles.Faces.Count > 0 ) meshComponent.HideInGame = tiles.HideMesh;

		var world = tiles.WorldTransform;
		foreach ( var face in tiles.Faces )
		{
			if ( faces is not null && !faces.Contains( face.Index ) ) continue;
			var set = face.Set >= 0 && face.Set < tiles.Sets.Count ? tiles.Sets[face.Set] : null;
			var placement = Solve( mesh, set, face, other => byFace.TryGetValue( other, out var painted ) && painted.Set == face.Set, world.Rotation );
			if ( placement.Tile < 0 || placement.Variant < 0 ) continue;
			var tile = set.Tiles[placement.Tile];
			var prefab = tile.Variants[placement.Variant].Prefab;
			var placed = prefab.Clone( new CloneConfig( Transform.Zero, container, true, $"{face.Index}: {tile.Name ?? "Tile"}" ) );
			placed.WorldTransform = world.ToWorld( placement.Transform );
		}
	}
}
