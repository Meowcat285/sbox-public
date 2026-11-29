using System;
using System.IO;

namespace Editor.VmapImport;

static partial class MapSceneImporter
{
	/// <summary>
	/// A Hammer edge property value as a <see cref="TileSet.EdgeRule"/>, or null for any. <paramref name="lossy"/> is
	/// set when the value asks for something a rule can't say (such as "anything but convex").
	/// </summary>
	internal static TileSet.EdgeRule? TileEdgeRule( string property, string value, out bool lossy )
	{
		lossy = false;
		if ( string.IsNullOrEmpty( value ) || value.StartsWith( '*' ) ) return null;
		bool not = value.StartsWith( '~' );
		var wanted = (not ? value[1..] : value).ToLowerInvariant();
		var name = property.ToLowerInvariant();
		bool convexity = name is "mesh_edge_convexity" or "mesh_edge_convexity_or_tileset";
		TileSet.EdgeRule? rule = wanted switch
		{
			"open" when name is "mesh_edge_connectivity" or "mesh_edge_convexity" => not ? TileSet.EdgeRule.Closed : TileSet.EdgeRule.Open,
			"closed" when name == "mesh_edge_connectivity" => not ? TileSet.EdgeRule.Open : TileSet.EdgeRule.Closed,
			"open_or_different_tileset" when name == "mesh_edge_convexity_or_tileset" => not ? TileSet.EdgeRule.Inside : TileSet.EdgeRule.Border,
			"flat" when convexity && !not => TileSet.EdgeRule.Flat,
			"convex" when convexity && !not => TileSet.EdgeRule.Convex,
			"concave" when convexity && !not => TileSet.EdgeRule.Concave,
			_ => null,
		};
		lossy = rule is null;
		return rule;
	}

	internal static bool IsTileEdgeProperty( string name ) => name.ToLowerInvariant() is "mesh_edge_connectivity" or "mesh_edge_convexity" or "mesh_edge_convexity_or_tileset";

	sealed partial class WorldConversion
	{
		/// <summary>
		/// Keep a Hammer tile mesh's painting as <see cref="MeshTiles"/>: its tile sets converted, each face with the tile
		/// Hammer placed chosen by hand, and Hammer's placements (deformed to their faces, proxies picked) moved under
		/// the Tiles child, named for their faces, so the Tiles tool can paint, erase and reroll them.
		/// </summary>
		void ConvertTileMesh( SourceNode node, GameObject result )
		{
			var tiles = result.Components.Create<MeshTiles>();
			var container = new GameObject( result, true, "Tiles" ) { LocalTransform = Transform.Zero };
			tiles.Container = container;
			var sets = new Dictionary<SourceNode, int>();
			var random = new Random( node.NodeId );
			foreach ( var record in node.TileFaces )
			{
				if ( !sets.TryGetValue( record.Set, out int index ) )
				{
					var map = System.IO.Path.GetFileNameWithoutExtension( record.SetMap );
					tiles.Sets.Add( conversion.ConvertTileSet( record.Set, $"{map}_{record.Set.Name}_{record.Set.NodeId}" ) );
					sets.Add( record.Set, index = tiles.Sets.Count - 1 );
				}
				int tile = conversion.TileIndex( record.Tile );
				tiles.Faces.Add( new MeshTiles.Face { Index = record.Face, Set = index, Tile = tile, Seed = random.Next() } );
				if ( !_objects.TryGetValue( record.Placement, out var placed ) || !placed.IsValid() ) continue;
				placed.SetParent( container, true );
				placed.Name = $"{record.Face}: {(tile >= 0 ? tiles.Sets[index].Tiles[tile].Name : placed.Name)}";
			}
			tiles.HideMesh = node.TileMeshHidden;
			if ( !node.TileMeshHidden ) return;
			foreach ( var mesh in result.Components.GetAll<MeshComponent>( FindMode.EverythingInSelf ) )
			{
				mesh.HideInGame = true;
				mesh.Collision = MeshComponent.CollisionType.None;
			}
		}
	}

	sealed partial class Conversion
	{
		public Dictionary<string, TileSet> TileSets { get; } = new( StringComparer.OrdinalIgnoreCase );
		readonly Dictionary<SourceNode, TileSet> _tileSetSources = new();
		readonly Dictionary<SourceNode, int> _tileIndices = new();

		/// <summary>A converted tile's index in its tile set, or -1.</summary>
		public int TileIndex( SourceNode tile ) => _tileIndices.GetValueOrDefault( tile, -1 );

		/// <summary>
		/// A Hammer tile set as a <see cref="TileSet"/>, each tile's contents as a prefab of its own. What carries over:
		/// base size, probability (as weight), the edge rules from Hammer's connectivity and convexity properties (Hammer's
		/// edge 0 runs along the tile's +X, so it is the -Y side), axis alignment, and whole-tile properties as options the
		/// tiles need. Group proxies keep the pick Hammer saved. Not carried over, and reported: custom edge and corner
		/// properties, and rules a single edge rule can't say.
		/// </summary>
		public TileSet ConvertTileSet( SourceNode setNode, string key )
		{
			if ( _tileSetSources.TryGetValue( setNode, out var existing ) ) return existing;
			key = SafeName( key );
			var output = DependencyPath( key + ".vmap", "tilesets", ".tileset" );
			var setData = setNode.TileElement;
			var set = new TileSet { FlatAngle = setData?.Get( "convexityAngle", 45f ) ?? 45f };
			var optionNames = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			var components = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
			foreach ( var property in setData?.Get<Element[]>( "properties", [] ) ?? [] )
			{
				components[property.Name] = property.Get( "componentTypeFlags", 1 );
				if ( IsTileEdgeProperty( property.Name ) || (property.Get( "componentTypeFlags", 1 ) & 1) == 0 || (property.Get( "targetTypeFlags", 1 ) & 1) == 0 ) continue;
				set.Options.Add( new TileSet.Option { Name = property.Name, Values = property.Get<string[]>( "values", [] ).ToList() } );
				optionNames.Add( property.Name );
			}

			int lost = 0, aligned = 0;
			foreach ( var tileNode in setNode.Children.Where( x => x.TypeString == "CMapTile" && x.TileElement is not null ) )
			{
				var data = tileNode.TileElement;
				var name = string.IsNullOrWhiteSpace( tileNode.Name ) ? $"Tile {tileNode.NodeId}" : tileNode.Name;
				var tile = new TileSet.Tile
				{
					Name = name,
					Weight = data.Get( "probability", 1f ),
					BaseSize = data.Get( "baseSize", new System.Numerics.Vector2( 256 ) ),
					FitToFace = true,
				};
				var names = data.Get<string[]>( "propertyNames", [] );
				var whole = data.Get<string[]>( "propertyValues", [] );
				// Hammer's edge i runs from corner i to i + 1, counter-clockwise from the tile's -X -Y corner.
				var rules = new TileSet.EdgeRule?[4];
				for ( int edge = 0; edge < 4; edge++ )
				{
					var values = data.Get<string[]>( $"edgePropertyValues{edge}", [] );
					for ( int p = 0; p < names.Length && p < values.Length; p++ )
					{
						if ( !IsTileEdgeProperty( names[p] ) )
						{
							// Values of whole-tile properties repeat on every edge; only edge and corner ones match there.
							if ( (components.GetValueOrDefault( names[p], 1 ) & 6) != 0 && !string.IsNullOrEmpty( values[p] ) && !values[p].StartsWith( '*' ) ) lost++;
							continue;
						}
						var rule = TileEdgeRule( names[p], values[p], out bool lossy );
						if ( lossy ) lost++;
						if ( rule is not null && rules[edge] is null ) rules[edge] = rule;
						else if ( rule is not null && rules[edge] != rule ) lost++;
					}
				}
				tile.Right = rules[0] ?? TileSet.EdgeRule.Any;
				tile.Forward = rules[1] ?? TileSet.EdgeRule.Any;
				tile.Left = rules[2] ?? TileSet.EdgeRule.Any;
				tile.Back = rules[3] ?? TileSet.EdgeRule.Any;
				for ( int p = 0; p < names.Length && p < whole.Length; p++ )
					if ( optionNames.Contains( names[p] ) && !string.IsNullOrEmpty( whole[p] ) && whole[p] != "*" ) tile.Needs[names[p]] = whole[p];
				// Hammer turns an aligned tile's +Y towards world X, Y or up; 3 is towards its highest edge, which up approximates.
				tile.Align = data.Get( "alignToAxis", -1 ) switch { 0 => TileSet.Alignment.X, 1 => TileSet.Alignment.Y, 2 => TileSet.Alignment.Up, 3 => TileSet.Alignment.Up, _ => TileSet.Alignment.None };
				if ( data.Get( "alignToAxis", -1 ) == 3 ) aligned++;

				var world = new SourceNode
				{
					Kind = NodeKind.World,
					Name = name,
					TypeString = "CMapWorld",
					Transform = tileNode.Transform.WithScale( 1 ),
					Children = tileNode.Children.Select( TilePrefabNode ).ToArray(),
					Meshes = [],
				};
				var placement = new SourceNode { Kind = NodeKind.Instance, Target = world, TargetMapPath = $"{key}/{SafeName( name )}_{tileNode.NodeId}.vmap", Children = [], Meshes = [] };
				tile.Variants.Add( new TileSet.Variant { Prefab = ConvertPrefab( placement ) } );
				_tileIndices[tileNode] = set.Tiles.Count;
				set.Tiles.Add( tile );
			}
			if ( lost > 0 ) Warnings.Add( $"Tile set '{key}': {lost} custom edge or corner property values aren't kept; tiles match by their connectivity and convexity edges and whole-tile options only." );
			if ( aligned > 0 ) Warnings.Add( $"Tile set '{key}': {aligned} tiles turn towards their highest edge in Hammer; they keep their +Y up instead." );

			TileSets.Add( output, set );
			var assetPath = Path.GetRelativePath( assetsPath, output ).NormalizeFilename( false, false );
			set.RegisterWeakResourceId( assetPath );
			set.Register( assetPath );
			_tileSetSources.Add( setNode, set );
			return set;
		}

		/// <summary>
		/// A tile's contents for its own prefab. Proxy instances become owned instances there, so the group they show is
		/// placed and its definition, which lives outside the tile, isn't.
		/// </summary>
		static SourceNode TilePrefabNode( SourceNode node )
		{
			var copy = node.ShallowCopy();
			if ( copy.TypeString == "CMapProxyInstance" ) copy.TypeString = "CMapInstance";
			copy.Children = node.Children.Select( TilePrefabNode ).ToArray();
			return copy;
		}

		static string SafeName( string name )
		{
			var invalid = Path.GetInvalidFileNameChars();
			var chars = name.Select( c => invalid.Contains( c ) || c is '/' or '\\' or ' ' ? '_' : char.ToLowerInvariant( c ) ).ToArray();
			return new string( chars );
		}
	}
}
