using Borealis.Source2;
using Borealis.Source2.Materials;
using Borealis.Source2.Models;
using Borealis.Source2.Resources;
using Borealis.Source2.World;
using Editor.VmapImport;
using System;
using System.Collections.Generic;
using System.IO;
using Node = Editor.VmapImport.MapSceneImporter.SourceNode;
using NodeKind = Editor.VmapImport.MapSceneImporter.NodeKind;

namespace EditorTests;

/// <summary>
/// The VMAP importer's reading of every <c>.vmap</c> in the repo, and of the maps whose compiled <c>.vpk</c> is current,
/// against what Hammer's compile made of them: the entity lump's classes and transforms, and the world geometry's
/// materials and triangles. Compiled files are read by Borealis.Source2, materials' compile flags included, so nothing
/// here needs the engine's resource system.
/// </summary>
[TestClass, DoNotParallelize]
public class VmapImportTests : SceneTests.SceneTest
{
	static string Game => Environment.CurrentDirectory;
	static string Core => Path.Combine( Game, "core" );

	static IEnumerable<string> RepoVmaps() => Directory.EnumerateFiles( Game, "*.vmap", SearchOption.AllDirectories )
		.Where( x => !Path.GetRelativePath( Game, x ).Replace( '\\', '/' ).StartsWith( "download/" ) )
		.Order( StringComparer.Ordinal );

	/// <summary>An entity as placed in the world: its class, where it is, and the model it draws, if any.</summary>
	internal readonly record struct Placed( string Class, Vector3 Position, Rotation Rotation, string Model );

	/// <summary>
	/// What the importer read from a map, flattened as Hammer's compile flattens it: instance and prefab contents at their
	/// placements, entities, and the world's drawn faces in world space.
	/// </summary>
	internal sealed class Flattened
	{
		public List<Placed> Entities { get; } = [];
		public List<(string Material, Vector3[] Corners)> WorldFaces { get; } = [];

		/// <summary>Triangles per material: a polygon with n corners is n - 2.</summary>
		public Dictionary<string, int> Triangles() => Count( false );

		/// <summary>
		/// Triangles per material with every other world corner that lies on a polygon's edge (a T-junction) splitting it,
		/// n + k - 2: the most the compiler makes, as it splits edges at T-junctions.
		/// </summary>
		public Dictionary<string, int> TrianglesWithSplits() => Count( true );

		Dictionary<string, int> Count( bool splits )
		{
			var result = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
			var points = splits ? WorldFaces.SelectMany( f => f.Corners ).Distinct().ToArray() : [];
			foreach ( var (material, corners) in WorldFaces )
			{
				int extra = 0;
				for ( int i = 0; i < corners.Length && splits; i++ )
				{
					var a = corners[i];
					var ab = corners[(i + 1) % corners.Length] - a;
					var length = ab.Length;
					if ( length < 0.01f ) continue;
					var direction = ab / length;
					foreach ( var p in points )
					{
						var t = Vector3.Dot( p - a, direction );
						if ( t > 0.01f && t < length - 0.01f && (a + direction * t - p).Length < 0.01f ) extra++;
					}
				}
				result[material] = result.GetValueOrDefault( material ) + corners.Length + extra - 2;
			}
			return result;
		}
	}

	/// <summary>
	/// Reads <paramref name="file"/> with the importer's reader and flattens it. Instance and prefab placements move their
	/// target's contents rigidly from the target's pivot to the placement, as the scene conversion does; definitions that a
	/// placement owns aren't drawn where they're defined.
	/// </summary>
	internal static Flattened Flatten( string file, CompiledMaterials materials )
	{
		Node world;
		var previous = (MapSceneImporter.ResourceLookup, Editor.FileSystem.Content);
		MapSceneImporter.ResourceLookup = materials;
		Editor.FileSystem.Content = MountedContent();
		try { world = new MapSceneImporter.VmapReader().ReadWorld( file ); }
		finally { (MapSceneImporter.ResourceLookup, Editor.FileSystem.Content) = previous; }

		var result = new Flattened();
		void Visit( Node node, Transform frame, bool underEntity, HashSet<Node> definitions )
		{
			var at = frame.ToWorld( node.Transform );
			if ( node.Kind == NodeKind.Entity )
			{
				result.Entities.Add( new( node.Entity.TypeName, at.Position, at.Rotation, node.Entity.GetString( "model" ) ) );
				underEntity = true;
			}
			foreach ( var mesh in node.Meshes )
			{
				// An entity's meshes compile into its own model, not the world's.
				if ( underEntity ) break;
				var m = mesh.Mesh;
				foreach ( var face in m.FaceHandles )
				{
					var material = m.GetFaceMaterial( face );
					if ( materials.Int( material, "mapbuilder.nodraw" ) != 0 ) continue;
					var corners = m.GetFaceVertices( face ).Select( v => at.PointToWorld( m.GetVertexPosition( v ) ) ).ToArray();
					result.WorldFaces.Add( (material?.ResourcePath ?? "", corners) );
				}
			}
			foreach ( var child in node.Children )
				if ( child.OwnsTarget ) (definitions = new( definitions )).Add( child.Target );
			if ( node.Kind == NodeKind.Instance && node.Target is { } target )
			{
				var placement = at.WithScale( 1 );
				var pivot = target.Transform.WithScale( 1 );
				var rotation = placement.Rotation * pivot.Rotation.Inverse;
				var inner = new Transform( placement.Position - rotation * pivot.Position, rotation );
				foreach ( var child in target.Children ) Visit( child, inner, underEntity, definitions );
			}
			foreach ( var child in node.Children )
				if ( !definitions.Contains( child ) ) Visit( child, frame, underEntity, definitions );
		}
		Visit( world, Transform.Zero, false, [] );
		return result;
	}

	/// <summary>
	/// The importer's reader reads every <c>.vmap</c> in the repo, prefabs and instances resolved, without throwing.
	/// </summary>
	[TestMethod]
	public void ReadsEveryVmapInTheRepo()
	{
		var files = RepoVmaps().ToArray();
		Assert.IsTrue( files.Length >= 140, $"found only {files.Length} .vmap files" );
		var materials = new CompiledMaterials( new ContentFiles( Core ) );
		var failures = new List<string>();
		int faces = 0, entities = 0;
		foreach ( var file in files )
		{
			try
			{
				var flat = Flatten( file, materials );
				faces += flat.WorldFaces.Count;
				entities += flat.Entities.Count;
			}
			catch ( Exception e )
			{
				failures.Add( $"{Path.GetRelativePath( Game, file )}: {e.GetType().Name}: {e.Message}\n{string.Join( "\n", e.StackTrace?.Split( '\n' ).Take( 4 ) ?? [] )}" );
			}
		}
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
		Assert.IsTrue( faces > 1000 && entities > 100, $"{faces} faces, {entities} entities" );
	}

	/// <summary>
	/// Maps whose compiled <c>.vpk</c> is current with their <c>.vmap</c>. The four prefab packages in
	/// <c>maps/prefabs</c> were compiled from older sources (their entities sit elsewhere), so they aren't compared.
	/// </summary>
	public static IEnumerable<object[]> CompiledMaps =>
	[
		["maps/error", ""],
		["maps/dev/preview_flat", ""],
		["maps/editor/toolscene_default", ""],
		["maps/editor/toolscene_lighting_basic_interior", ""],
		["maps/editor/toolscene_lighting_basic_interior_factory", ""],
		["maps/editor/toolscene_lighting_basic_overcast", ""],
		// The sun was turned (yaw 2 to 160) in these two after they were compiled; its pitch, roll and position agree.
		["maps/editor/toolscene_lighting_basic_sunny", "light_environment"],
		["maps/editor/toolscene_lighting_basic_sunset", "light_environment"],
		["maps/editor/toolscene_lighting_dark", ""],
		["maps/editor/toolscene_lighting_interior_dark", ""],
		["maps/editor/toolscene_lighting_studio", ""],
	];

	/// <summary>
	/// What the importer reads from a map against Hammer's compile of it. Every entity in the compiled lump (but
	/// worldspawn) is one the importer read, of the same class, at the same position and rotation, and the importer has
	/// no others (but <c>prop_static</c>, which compiles into world nodes, where its model and position are compared).
	/// The world draws the same materials, and each material's triangles are at least the source polygons' and at most
	/// that with the T-junction splits the compiler makes.
	/// </summary>
	/// <param name="map">The map, without its extension.</param>
	/// <param name="turnedSinceCompile">An entity class whose rotation was edited in the source after the compile.</param>
	[TestMethod]
	[DynamicData( nameof( CompiledMaps ) )]
	public void MatchesHammersCompile( string map, string turnedSinceCompile )
	{
		var (compiled, compiledTriangles, staticProps) = ReadCompile( map );
		var flat = Flatten( Path.Combine( Core, map + ".vmap" ), new CompiledMaterials( new ContentFiles( Core ) ) );
		var problems = new List<string>();

		// Entities: match each compiled one to an unmatched imported one of its class, position and rotation.
		var imported = flat.Entities.Where( e => e.Class != "prop_static" ).ToList();
		foreach ( var entity in compiled )
		{
			var position = (Vector3)entity.Origin;
			var angles = entity.Angles;
			var rotation = new Angles( angles.X, angles.Y, angles.Z ).ToRotation();
			bool turned = entity.ClassName == turnedSinceCompile;
			int match = imported.FindIndex( e => e.Class == entity.ClassName && e.Position.Distance( position ) < 0.01f &&
				(turned || MathF.Abs( Rotation.Difference( e.Rotation, rotation ).Angle() ) < 0.1f) );
			if ( match < 0 ) problems.Add( $"compiled {entity.ClassName} at {position} {angles} isn't imported" );
			else imported.RemoveAt( match );
		}
		foreach ( var extra in imported ) problems.Add( $"imported {extra.Class} at {extra.Position} isn't compiled" );

		var props = flat.Entities.Where( e => e.Class == "prop_static" ).ToList();
		foreach ( var (model, position) in staticProps )
		{
			int match = props.FindIndex( p => string.Equals( Path.ChangeExtension( p.Model, null ), Path.ChangeExtension( model, null ), StringComparison.OrdinalIgnoreCase ) &&
				p.Position.Distance( position ) < 0.01f );
			if ( match < 0 ) problems.Add( $"compiled prop {model} at {position} isn't imported" );
			else props.RemoveAt( match );
		}
		foreach ( var extra in props ) problems.Add( $"imported prop_static {extra.Model} at {extra.Position} isn't compiled" );

		// World geometry: the same materials, and triangles between the polygons' and the polygons' split at T-junctions.
		var least = flat.Triangles();
		var most = flat.TrianglesWithSplits();
		foreach ( var material in compiledTriangles.Keys.Union( least.Keys, StringComparer.OrdinalIgnoreCase ).Order() )
		{
			int c = compiledTriangles.GetValueOrDefault( material ), l = least.GetValueOrDefault( material ), m = most.GetValueOrDefault( material );
			if ( c < l || c > m ) problems.Add( $"{material}: {c} compiled triangles, imported {l} (up to {m} split at T-junctions)" );
		}

		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
		Assert.IsTrue( compiled.Count > 0 || compiledTriangles.Count > 0, "nothing compared" );
	}

	/// <summary>
	/// Hammer's compile of <paramref name="map"/>, read by Borealis.Source2: its lump entities but worldspawn, its world
	/// triangles per material, and the static props the compile moved into world nodes.
	/// </summary>
	static (List<MapEntity> Entities, Dictionary<string, int> Triangles, List<(string Model, Vector3 Position)> StaticProps) ReadCompile( string map )
	{
		using var package = VpkFile.Open( Path.Combine( Core, map + ".vpk" ) );
		var content = new ContentFiles( Core );
		content.AddPackage( package );
		var world = WorldFile.Load( content, map + "/world.vwrld" );

		var compiled = new List<MapEntity>();
		void Lump( string path )
		{
			var lump = EntityLump.Load( content, path );
			compiled.AddRange( lump.Entities.Where( e => e.ClassName != "worldspawn" ) );
			foreach ( var child in lump.ChildLumps ) Lump( child );
		}
		foreach ( var lump in world.EntityLumps ) Lump( lump );

		var compiledTriangles = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
		var staticProps = new List<(string Model, Vector3 Position)>();
		foreach ( var node in world.Nodes )
		{
			foreach ( var obj in node.SceneObjects )
			{
				if ( !obj.Model.StartsWith( map + "/", StringComparison.OrdinalIgnoreCase ) )
				{
					staticProps.Add( (obj.Model, (Vector3)obj.Transform.Translation) );
					continue;
				}
				foreach ( var draw in ModelFile.Load( content, obj.Model ).Meshes.SelectMany( m => m.DrawCalls ) )
					compiledTriangles[draw.Material] = compiledTriangles.GetValueOrDefault( draw.Material ) + draw.IndexCount / 3;
			}
			Assert.AreEqual( 0, node.Aggregates.Count, "aggregates aren't compared" );
		}
		return (compiled, compiledTriangles, staticProps);
	}

	static Rotation RotationOf( MapEntity entity ) => new Angles( entity.Angles.X, entity.Angles.Y, entity.Angles.Z ).ToRotation();

	/// <summary>
	/// The component each entity class becomes in the scene. A class not listed becomes a GameObject named after the
	/// entity (its targetname, else its class).
	/// </summary>
	static readonly Dictionary<string, Type[]> EntityComponents = new()
	{
		["light_omni"] = [typeof( PointLight )],
		["light_capsule"] = [typeof( PointLight )],
		["light_spot"] = [typeof( SpotLight )],
		["light_rect"] = [typeof( SpotLight )],
		["light_environment"] = [typeof( DirectionalLight )],
		["light_directional"] = [typeof( DirectionalLight )],
		["info_player_start"] = [typeof( SpawnPoint )],
		["env_sky"] = [typeof( SkyBox2D )],
		["env_cubemap"] = [typeof( EnvmapProbe )],
		["env_cubemap_box"] = [typeof( EnvmapProbe )],
		["env_light_probe_volume"] = [typeof( IndirectLightVolume )],
		["env_combined_light_probe_volume"] = [typeof( EnvmapProbe ), typeof( IndirectLightVolume )],
#pragma warning disable CS0618 // Legacy Hammer fog entities.
		["env_cubemap_fog"] = [typeof( CubemapFog )],
		["env_gradient_fog"] = [typeof( GradientFog )],
#pragma warning restore CS0618
		["env_volumetric_fog_controller"] = [typeof( VolumetricFogController )],
		["env_volumetric_fog_volume"] = [typeof( VolumetricFogVolume )],
		["prop_physics"] = [typeof( Prop )],
		["prop_dynamic"] = [typeof( Prop )],
		["prop_animated"] = [typeof( Prop )],
	};

	/// <summary>The scene components that stand for an entity, for finding scene entities the compile doesn't have.</summary>
	static readonly Type[] EntityMarkers = [typeof( Light ), typeof( SpawnPoint ), typeof( SkyBox2D ), typeof( EnvmapProbe ),
		typeof( LightProbeVolume ), typeof( IndirectLightVolume ), typeof( Prop ), typeof( VolumetricFogController ), typeof( VolumetricFogVolume )];

	static bool IsProp( GameObject obj ) => obj.Components.Get<Prop>( FindMode.EverythingInSelf ) is not null ||
		obj.Components.Get<ModelRenderer>( FindMode.EverythingInSelf ) is not null;

	/// <summary>
	/// The scene the importer makes of a map against Hammer's compile of it. Every entity in the compiled lump (but
	/// worldspawn) is a GameObject in the converted scene at the same world position and rotation, with the component its
	/// class converts to (<see cref="EntityComponents"/>), or named after it when its class has none; and the scene has no
	/// entity components the compile lacks. <c>prop_static</c> compiles into world nodes: each is a GameObject with a prop
	/// or model renderer at its position. Resources are stand-ins (<see cref="CompiledMaterials"/>), so props have no model
	/// here; the reader's comparison checks their model paths.
	/// </summary>
	[TestMethod]
	[DynamicData( nameof( CompiledMaps ) )]
	public void SceneMatchesHammersCompile( string map, string turnedSinceCompile )
	{
		var (compiled, _, staticProps) = ReadCompile( map );
		var assets = Directory.CreateTempSubdirectory( "vmapimport" );
		var previous = Editor.FileSystem.Content;
		Editor.FileSystem.Content = MountedContent();
		var problems = new List<string>();
		try
		{
			using var import = new MapSceneImporter.InMemoryImport( Path.Combine( Core, map + ".vmap" ), assets.FullName,
				new CompiledMaterials( new ContentFiles( Core ) ) );
			var objects = import.Scene.GetAllObjects( false ).Where( x => x is not Scene ).ToList();
			var unmatched = new HashSet<GameObject>( objects );

			static bool At( GameObject obj, Vector3 position, Rotation? rotation ) => obj.WorldPosition.Distance( position ) < 0.01f &&
				(rotation is null || MathF.Abs( Rotation.Difference( obj.WorldRotation, rotation.Value ).Angle() ) < 0.1f);

			foreach ( var entity in compiled )
			{
				var position = (Vector3)entity.Origin;
				Rotation? rotation = entity.ClassName == turnedSinceCompile ? null : RotationOf( entity );
				Func<GameObject, bool> matches = EntityComponents.TryGetValue( entity.ClassName, out var types )
					? obj => types.All( t => obj.Components.Get( t, FindMode.EverythingInSelf ) is not null )
					: obj => obj.Name == (entity.String( "targetname" ) is { Length: > 0 } name ? name : entity.ClassName);
				var match = unmatched.FirstOrDefault( obj => matches( obj ) && At( obj, position, rotation ) );
				if ( match is null ) problems.Add( $"compiled {entity.ClassName} at {position} {entity.Angles} isn't in the scene" );
				else unmatched.Remove( match );

				// Light probe volumes bake in the scene, over the box Hammer baked
				if ( match?.Components.Get<IndirectLightVolume>( FindMode.EverythingInSelf ) is { } volume )
				{
					var box = new BBox( entity.Vector( "box_mins", new Vector3( -72 ) ), entity.Vector( "box_maxs", new Vector3( 72 ) ) );
					if ( volume.Bounds.Mins.Distance( box.Mins ) > 0.01f || volume.Bounds.Maxs.Distance( box.Maxs ) > 0.01f )
						problems.Add( $"{entity.ClassName} at {position}: indirect light volume {volume.Bounds}, compiled box {box}" );
					if ( volume.ProbeDensity != MapSceneImporter.ProbeDensity( entity.Float( "voxel_size", 48 ) ) )
						problems.Add( $"{entity.ClassName} at {position}: density {volume.ProbeDensity} for voxel size {entity.Float( "voxel_size", 48 )}" );
				}
			}
			foreach ( var (model, position) in staticProps )
			{
				var match = unmatched.FirstOrDefault( obj => IsProp( obj ) && At( obj, position, null ) );
				if ( match is null ) problems.Add( $"compiled prop {model} at {position} isn't in the scene" );
				else unmatched.Remove( match );
			}
			foreach ( var obj in unmatched )
				if ( EntityMarkers.Any( t => obj.Components.Get( t, FindMode.EverythingInSelf ) is not null ) || IsProp( obj ) )
					problems.Add( $"scene {obj.Name} at {obj.WorldPosition} isn't compiled" );
			Assert.IsTrue( objects.Count > 0, "empty scene" );
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			assets.Delete( true );
		}
		Assert.AreEqual( 0, problems.Count, string.Join( "\n", problems ) );
	}

	/// <summary>What the editor mounts as content: references outside a map's own folder resolve through it.</summary>
	static AggregateFileSystem MountedContent()
	{
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( Game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( Game, root ) ) );
		return content;
	}
}

/// <summary>
/// Resources without the engine's resource system: a named stand-in per material path, with the flags its compiled
/// <c>.vmat_c</c> carries, read by Borealis.Source2. Other resources (models, textures, sounds) aren't loaded.
/// </summary>
internal sealed class CompiledMaterials( ContentFiles content ) : MapSceneImporter.ResourceSource
{
	readonly Dictionary<string, Material> materials = new( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<Material, MaterialFile> files = new();
	static readonly System.Reflection.PropertyInfo resourcePath = typeof( Resource ).GetProperty( nameof( Resource.ResourcePath ) );

	public override Material Load( string path )
	{
		path = path.Replace( '\\', '/' ).TrimStart( '/' );
		if ( materials.TryGetValue( path, out var material ) ) return material;
		// Never handed to the engine: the importer only names it on mesh faces and asks this class for its flags.
		material = (Material)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject( typeof( Material ) );
		GC.SuppressFinalize( material );
		material.Name = path;
		resourcePath.SetValue( material, path );
		materials.Add( path, material );
		if ( content.TryRead( path ) is { } bytes ) files.Add( material, MaterialFile.Read( bytes ) );
		return material;
	}

	MaterialFile File( Material material ) => material is null ? null : files.GetValueOrDefault( material );

	public override int Int( Material material, string name, int fallback = 0 )
		=> File( material )?.IntAttributes.TryGetValue( name, out var value ) == true ? value : fallback;

	public override float Float( Material material, string name, float fallback = 0 )
		=> File( material )?.FloatAttributes.TryGetValue( name, out var value ) == true ? value : fallback;

	public override bool Bool( Material material, string name ) => Int( material, name ) != 0;

	public override string Tags( Material material ) => File( material )?.StringAttributes.GetValueOrDefault( "mapbuilder.tags" );

	public override Surface Surface( Material material ) => null;

	public override Vector2Int? TextureSize( Material material, string name ) => null;

	public override Resource LoadResource( Type type, string path ) => type == typeof( Material ) ? Load( path ) : null;

	public override Texture LoadTexture( string path ) => null;

	public override SoundEvent FindSound( string name ) => null;

	public override T LoadGameResource<T>( string path ) => null;
}
