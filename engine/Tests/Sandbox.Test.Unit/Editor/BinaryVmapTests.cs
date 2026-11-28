using Editor.VmapImport;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using N = System.Numerics;
using Element = Editor.VmapImport.MapSceneImporter.Element;

namespace EditorTests;

/// <summary>
/// The VMAP importer's binary DMX reader, without the engine: hand-written files for each attribute type, and every
/// <c>.vmap</c> in the repo.
/// </summary>
[TestClass]
public class BinaryVmapTests
{
	/// <summary>
	/// Writes binary DMX version 9: a symbol table, an element directory, then each element's attributes.
	/// </summary>
	sealed class DmxWriter
	{
		readonly List<string> symbols = [];
		readonly List<(string Type, string Name)> elements = [];
		readonly List<List<(string Key, byte Type, Action<BinaryWriter> Value)>> attributes = [];

		public int Element( string type, string name )
		{
			Symbol( type );
			Symbol( name );
			elements.Add( (type, name) );
			attributes.Add( [] );
			return elements.Count - 1;
		}

		public void Add( int element, string key, byte type, Action<BinaryWriter> value )
		{
			Symbol( key );
			attributes[element].Add( (key, type, value) );
		}

		public int Symbol( string text )
		{
			int index = symbols.IndexOf( text );
			if ( index >= 0 ) return index;
			symbols.Add( text );
			return symbols.Count - 1;
		}

		public static void Text( BinaryWriter w, string text )
		{
			w.Write( Encoding.UTF8.GetBytes( text ) );
			w.Write( (byte)0 );
		}

		public byte[] Write( string header = "<!-- dmx encoding binary 9 format vmap 29 -->" )
		{
			// Values can name symbols; collect them all before writing the table.
			using var scratch = new BinaryWriter( new MemoryStream() );
			foreach ( var list in attributes )
				foreach ( var attribute in list ) attribute.Value( scratch );

			var stream = new MemoryStream();
			using var w = new BinaryWriter( stream );
			Text( w, header + "\n" );
			w.Write( 0 ); // no prefix attributes
			w.Write( symbols.Count );
			foreach ( var symbol in symbols ) Text( w, symbol );
			w.Write( elements.Count );
			foreach ( var (type, name) in elements )
			{
				w.Write( symbols.IndexOf( type ) );
				w.Write( symbols.IndexOf( name ) );
				w.Write( Guid.NewGuid().ToByteArray() );
			}
			foreach ( var list in attributes )
			{
				w.Write( list.Count );
				foreach ( var (key, type, value) in list )
				{
					w.Write( symbols.IndexOf( key ) );
					w.Write( type );
					value( w );
				}
			}
			return stream.ToArray();
		}
	}

	static Element[] Read( byte[] bytes, bool seekable = true )
	{
		using Stream stream = seekable ? new MemoryStream( bytes ) : new ForwardOnlyStream( bytes );
		return MapSceneImporter.BinaryVmap.Read( stream, "test.vmap" );
	}

	sealed class ForwardOnlyStream( byte[] bytes ) : MemoryStream( bytes )
	{
		public override bool CanSeek => false;
	}

	/// <summary>
	/// Every scalar attribute type reads back as its value, including element references forward in the directory.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void ReadsEveryScalarType( bool seekable )
	{
		var dmx = new DmxWriter();
		int root = dmx.Element( "CMapRootElement", "root" );
		int world = dmx.Element( "CMapWorld", "world" );
		dmx.Add( root, "world", 1, w => w.Write( world ) );
		dmx.Add( root, "nothing", 1, w => w.Write( -1 ) );
		dmx.Add( root, "int", 2, w => w.Write( -12345 ) );
		dmx.Add( root, "zero", 2, w => w.Write( 0 ) );
		dmx.Add( root, "float", 3, w => w.Write( 2.5f ) );
		dmx.Add( root, "yes", 4, w => w.Write( (byte)1 ) );
		dmx.Add( root, "no", 4, w => w.Write( (byte)0 ) );
		dmx.Add( root, "string", 5, w => w.Write( dmx.Symbol( "materials/dev/reflectivity_30.vmat" ) ) );
		dmx.Add( root, "binary", 6, w => { w.Write( 3 ); w.Write( new byte[] { 1, 2, 3 } ); } );
		dmx.Add( root, "time", 7, w => w.Write( 20000 ) );
		dmx.Add( root, "color", 8, w => w.Write( new byte[] { 10, 20, 30, 255 } ) );
		dmx.Add( root, "vector2", 9, w => { w.Write( 1f ); w.Write( 2f ); } );
		dmx.Add( root, "vector3", 10, w => { w.Write( 1f ); w.Write( 2f ); w.Write( 3f ); } );
		dmx.Add( root, "vector4", 11, w => { w.Write( 1f ); w.Write( 2f ); w.Write( 3f ); w.Write( 4f ); } );
		dmx.Add( root, "angles", 12, w => { w.Write( 0f ); w.Write( 90f ); w.Write( 0f ); } );
		dmx.Add( root, "quaternion", 13, w => { w.Write( 0f ); w.Write( 0f ); w.Write( 0f ); w.Write( 1f ); } );
		dmx.Add( root, "matrix", 14, w => w.Write( new byte[64] ) );
		dmx.Add( root, "uint64", 15, w => w.Write( 0x1234_5678_9abc_def0UL ) );
		dmx.Add( root, "uint8", 16, w => w.Write( (byte)200 ) );
		dmx.Add( world, "origin", 10, w => { w.Write( 4f ); w.Write( 5f ); w.Write( 6f ); } );

		var elements = Read( dmx.Write(), seekable );

		Assert.AreEqual( 2, elements.Length );
		var r = elements[0];
		Assert.AreEqual( "CMapRootElement", r.ClassName );
		Assert.AreEqual( "root", r.Name );
		Assert.AreSame( elements[1], r["world"] );
		Assert.AreEqual( "CMapWorld", elements[1].ClassName );
		Assert.IsNull( r["nothing"] );
		Assert.AreEqual( -12345, r["int"] );
		Assert.AreEqual( 0, r["zero"] );
		Assert.AreEqual( 2.5f, r["float"] );
		Assert.AreEqual( true, r["yes"] );
		Assert.AreEqual( false, r["no"] );
		Assert.AreEqual( "materials/dev/reflectivity_30.vmat", r["string"] );
		Assert.IsNull( r["binary"] );
		Assert.AreEqual( 20000, r["time"] );
		Assert.AreEqual( new Color32( 10, 20, 30, 255 ), r["color"] );
		Assert.AreEqual( new N.Vector2( 1, 2 ), r["vector2"] );
		Assert.AreEqual( new N.Vector3( 1, 2, 3 ), r["vector3"] );
		Assert.AreEqual( new N.Vector4( 1, 2, 3, 4 ), r["vector4"] );
		Assert.AreEqual( new N.Vector3( 0, 90, 0 ), r["angles"] );
		Assert.AreEqual( new N.Vector4( 0, 0, 0, 1 ), r["quaternion"] );
		Assert.IsNull( r["matrix"] );
		Assert.AreEqual( 0x1234_5678_9abc_def0UL, r["uint64"] );
		Assert.AreEqual( (byte)200, r["uint8"] );
		Assert.AreEqual( new N.Vector3( 4, 5, 6 ), elements[1]["origin"] );
	}

	/// <summary>
	/// Arrays (the type with bit 5 set) read as spans of their element type; string arrays are inline, not symbols.
	/// </summary>
	[TestMethod]
	public void ReadsArrays()
	{
		var dmx = new DmxWriter();
		int root = dmx.Element( "CMapRootElement", "root" );
		int a = dmx.Element( "CMapGroup", "a" );
		int b = dmx.Element( "CMapGroup", "b" );
		dmx.Add( root, "children", 1 | 32, w => { w.Write( 3 ); w.Write( b ); w.Write( -1 ); w.Write( a ); } );
		dmx.Add( root, "empty", 1 | 32, w => w.Write( 0 ) );
		dmx.Add( root, "ints", 2 | 32, w => { w.Write( 3 ); w.Write( 7 ); w.Write( -8 ); w.Write( 9 ); } );
		dmx.Add( root, "floats", 3 | 32, w => { w.Write( 2 ); w.Write( 0.5f ); w.Write( -1.5f ); } );
		dmx.Add( root, "flags", 4 | 32, w => { w.Write( 3 ); w.Write( new byte[] { 1, 0, 1 } ); } );
		dmx.Add( root, "names", 5 | 32, w => { w.Write( 2 ); DmxWriter.Text( w, "first" ); DmxWriter.Text( w, "second" ); } );
		dmx.Add( root, "blobs", 6 | 32, w => { w.Write( 2 ); w.Write( 1 ); w.Write( (byte)9 ); w.Write( 0 ); } );
		dmx.Add( root, "positions", 10 | 32, w => { w.Write( 2 ); for ( int i = 0; i < 6; i++ ) w.Write( (float)i ); } );
		dmx.Add( root, "colors", 8 | 32, w => { w.Write( 1 ); w.Write( new byte[] { 1, 2, 3, 4 } ); } );
		dmx.Add( root, "ids", 15 | 32, w => { w.Write( 2 ); w.Write( 1UL ); w.Write( ulong.MaxValue ); } );
		dmx.Add( root, "bytes", 16 | 32, w => { w.Write( 2 ); w.Write( (byte)5 ); w.Write( (byte)6 ); } );

		var elements = Read( dmx.Write() );
		var r = elements[0];

		var children = r.GetArray<Element>( "children" );
		Assert.AreEqual( 3, children.Length );
		Assert.AreSame( elements[2], children[0] );
		Assert.IsNull( children[1] );
		Assert.AreSame( elements[1], children[2] );
		// A null child has no scene node; SceneChildren leaves it out.
		CollectionAssert.AreEqual( new[] { elements[2], elements[1] }, r.SceneChildren );
		Assert.AreEqual( 0, r.GetArray<Element>( "empty" ).Length );
		CollectionAssert.AreEqual( new[] { 7, -8, 9 }, r.Numbers<int>( "ints" ).ToArray() );
		CollectionAssert.AreEqual( new[] { 0.5f, -1.5f }, r.Numbers<float>( "floats" ).ToArray() );
		CollectionAssert.AreEqual( new byte[] { 1, 0, 1 }, (byte[])r["flags"] );
		CollectionAssert.AreEqual( new[] { "first", "second" }, r.GetArray<string>( "names" ) );
		Assert.IsNull( r["blobs"] );
		CollectionAssert.AreEqual( new[] { new N.Vector3( 0, 1, 2 ), new N.Vector3( 3, 4, 5 ) }, r.Numbers<N.Vector3>( "positions" ).ToArray() );
		CollectionAssert.AreEqual( new[] { new Color32( 1, 2, 3, 4 ) }, r.Numbers<Color32>( "colors" ).ToArray() );
		CollectionAssert.AreEqual( new[] { 1UL, ulong.MaxValue }, r.Numbers<ulong>( "ids" ).ToArray() );
		CollectionAssert.AreEqual( new byte[] { 5, 6 }, r.Numbers<byte>( "bytes" ).ToArray() );
	}

	/// <summary>
	/// An element in another file (index -2 and its GUID as text) reads as a null reference.
	/// </summary>
	[TestMethod]
	public void ExternalReferencesReadAsNull()
	{
		var dmx = new DmxWriter();
		int root = dmx.Element( "CMapRootElement", "root" );
		dmx.Add( root, "external", 1, w => { w.Write( -2 ); DmxWriter.Text( w, Guid.NewGuid().ToString() ); } );
		dmx.Add( root, "after", 2, w => w.Write( 42 ) );

		var r = Read( dmx.Write() )[0];

		Assert.IsNull( r["external"] );
		Assert.AreEqual( 42, r["after"] );
	}

	/// <summary>
	/// Headers that aren't a VMAP, encodings and schemas outside what the reader knows, and truncated files are refused with
	/// an error rather than read as garbage.
	/// </summary>
	[TestMethod]
	[DataRow( "<!-- dmx encoding binary 9 format model 22 -->", typeof( InvalidDataException ) )]
	[DataRow( "<!-- dmx encoding binary 10 format vmap 29 -->", typeof( NotSupportedException ) )]
	[DataRow( "<!-- dmx encoding binary 9 format vmap 31 -->", typeof( NotSupportedException ) )]
	[DataRow( "<!-- dmx encoding unknown 1 format vmap 29 -->", typeof( NotSupportedException ) )]
	[DataRow( "not a dmx file at all", typeof( Exception ) )]
	public void RefusesUnknownHeaders( string header, Type error )
	{
		var dmx = new DmxWriter();
		dmx.Element( "CMapRootElement", "root" );
		var bytes = dmx.Write( header );
		Assert.IsInstanceOfType( Thrown( () => Read( bytes ) ), error );
	}

	static Exception Thrown( Action action )
	{
		try { action(); }
		catch ( Exception e ) { return e; }
		return null;
	}

	/// <summary>
	/// A file cut short anywhere in its last attribute is an error.
	/// </summary>
	[TestMethod]
	public void RefusesTruncatedFiles()
	{
		var dmx = new DmxWriter();
		int root = dmx.Element( "CMapRootElement", "root" );
		dmx.Add( root, "positions", 10 | 32, w => { w.Write( 2 ); for ( int i = 0; i < 6; i++ ) w.Write( (float)i ); } );
		var bytes = dmx.Write();

		for ( int length = bytes.Length - 1; length > bytes.Length - 30; length-- )
		{
			var cut = bytes[..length];
			Assert.IsNotNull( Thrown( () => Read( cut ) ), $"read {length} of {bytes.Length} bytes" );
		}
	}

	static string GameFolder()
	{
		for ( var folder = new DirectoryInfo( AppContext.BaseDirectory ); folder is not null; folder = folder.Parent )
			if ( Directory.Exists( Path.Combine( folder.FullName, "game", "core", "maps" ) ) ) return Path.Combine( folder.FullName, "game" );
		throw new DirectoryNotFoundException( "No game/core/maps above the test's folder." );
	}

	internal static IEnumerable<string> RepoVmaps()
	{
		var game = GameFolder();
		return Directory.EnumerateFiles( game, "*.vmap", SearchOption.AllDirectories )
			.Where( x => !Path.GetRelativePath( game, x ).Replace( '\\', '/' ).StartsWith( "download/" ) )
			.Order( StringComparer.Ordinal );
	}

	/// <summary>
	/// Every <c>.vmap</c> in the repo reads: a <c>CMapRootElement</c> first, whose world is a <c>CMapWorld</c>, and whose
	/// meshes' half-edge arrays agree in length with each other.
	/// </summary>
	[TestMethod]
	public void ReadsEveryVmapInTheRepo()
	{
		var files = RepoVmaps().ToArray();
		Assert.IsTrue( files.Length >= 140, $"found only {files.Length} .vmap files" );
		var failures = new List<string>();
		int meshes = 0;
		foreach ( var file in files )
		{
			try
			{
				using var stream = File.OpenRead( file );
				var elements = MapSceneImporter.BinaryVmap.Read( stream, file );
				Assert.AreEqual( "CMapRootElement", elements[0].ClassName );
				Assert.AreEqual( "CMapWorld", elements[0].Get<Element>( "world" ).ClassName );
				foreach ( var mesh in elements.Where( x => x.ClassName == "CMapMesh" && x.ContainsKey( "meshData" ) ) )
				{
					var data = mesh.Get<Element>( "meshData" );
					int edges = data.Numbers<int>( "edgeVertexIndices" ).Length;
					Assert.AreEqual( edges, data.Numbers<int>( "edgeOppositeIndices" ).Length );
					Assert.AreEqual( edges, data.Numbers<int>( "edgeNextIndices" ).Length );
					Assert.AreEqual( edges, data.Numbers<int>( "edgeFaceIndices" ).Length );
					Assert.AreEqual( data.Numbers<int>( "faceEdgeIndices" ).Length, data.Numbers<int>( "faceDataIndices" ).Length );
					meshes++;
				}
			}
			catch ( Exception e )
			{
				failures.Add( $"{Path.GetFileName( file )}: {e.Message}" );
			}
		}
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
		Assert.IsTrue( meshes > 0, "no meshes in any map" );
	}

	/// <summary>
	/// What two maps hold, as counted by a separate reader: elements by class, and the entity classes.
	/// </summary>
	[TestMethod]
	[DataRow( "core/maps/prefabs/toilet_a.vmap", 31, 7, "phys_hinge:2 prop_physics:4 prop_static:1" )]
	[DataRow( "core/maps/editor/toolscene_default.vmap", 23, 4, "env_combined_light_probe_volume:1 env_sky:1 info_player_start:1 light_environment:1" )]
	public void ReadsKnownMaps( string file, int elementCount, int entityCount, string entityClasses )
	{
		using var stream = File.OpenRead( Path.Combine( GameFolder(), file ) );
		var elements = MapSceneImporter.BinaryVmap.Read( stream, file );

		Assert.AreEqual( elementCount, elements.Length );
		var entities = elements.Where( x => x.ClassName == "CMapEntity" ).ToArray();
		Assert.AreEqual( entityCount, entities.Length );
		var classes = entities.Select( x => x.Get<Element>( "entity_properties" ).Get<string>( "classname" ) )
			.GroupBy( x => x ).OrderBy( x => x.Key, StringComparer.Ordinal ).Select( x => $"{x.Key}:{x.Count()}" );
		Assert.AreEqual( entityClasses, string.Join( " ", classes ) );
		// Every entity is in the world's tree.
		var reachable = new HashSet<Element>();
		void Walk( Element e )
		{
			if ( e is null || !reachable.Add( e ) ) return;
			foreach ( var child in e.Get<Element[]>( "children", [] ) ) Walk( child );
		}
		Walk( elements[0].Get<Element>( "world" ) );
		Assert.IsTrue( entities.All( reachable.Contains ) );
	}
}
