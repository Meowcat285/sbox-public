using System;
using Sandbox.Generator;
using System.IO;
using System.Reflection;

namespace EngineTests;

/// <summary>
/// Game code's typed class for a Slang surface (<see cref="SurfaceClassWriter"/>), compiled against the engine and used on
/// real materials: its properties read and set the material's own values, so two objects on one material agree, one made
/// on a material that has values reads them, a texture set to null reads as what the material still has, and integers past
/// float's exact range come back exactly. A new material of it reads its fields' defaults.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SurfaceClassMaterialTests
{
	const string Rock = "sbox-surface\t1\ntype\tRock\nshader\tshaders/complex.shader\nfile\trock.slang\n"
		+ "field\tTint\tTint\tfloat\t3\t1,0.5,0.25\tColor\t\t\t\n"
		+ "field\tRoughnessScale\tRoughnessScale\tfloat\t1\t1\tRoughness\t0\t2\t\n"
		+ "field\tUseMask\tUseMask\tbool\t1\t1\t\t\t\t\n"
		+ "field\tColor\tColor\ttexture\t1\t\tColor\t\t\tsrgb\n"
		+ "field\tCount\tCount\tint\t1\t5\t\t\t\t\n"
		+ "field\tLayers\tLayers\tuint\t1\t3\t\t\t\t\n";

	static Type rock;

	/// <summary>The class as game code gets it (SurfaceClassWriter from the surface's description), compiled against the engine.</summary>
	static Task<Type> RockType()
	{
		if ( rock is not null ) return Task.FromResult( rock );
		var code = SurfaceClassWriter.Write( Rock, "SurfaceClassMaterial" );
		Assert.IsNotNull( code );
		var references = AppDomain.CurrentDomain.GetAssemblies().Where( a => !a.IsDynamic && !string.IsNullOrEmpty( a.Location ) )
			.Select( a => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile( a.Location ) );
		var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create( "SurfaceClassMaterial" + Guid.NewGuid().ToString( "N" ),
			[Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText( code )], references,
			new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions( Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary ) );
		using var stream = new MemoryStream();
		var emitted = compilation.Emit( stream );
		Assert.IsTrue( emitted.Success, string.Join( "\n", emitted.Diagnostics ) + "\n" + code );
		return Task.FromResult( rock = Assembly.Load( stream.ToArray() ).GetType( "SurfaceClassMaterial.Surfaces.Rock", true ) );
	}

	static object On( Type type, Material material ) => Activator.CreateInstance( type, material );

	static T Get<T>( object surface, string name ) => (T)surface.GetType().GetProperty( name ).GetValue( surface );

	static void Set( object surface, string name, object value ) => surface.GetType().GetProperty( name ).SetValue( surface, value );

	static Material Fresh() => Material.Load( "materials/dev/primary_white.vmat" ).CreateCopy();

	[TestMethod]
	public async Task TwoObjectsOnOneMaterialAgree()
	{
		var type = await RockType();
		var material = Fresh();
		var a = On( type, material );
		var b = On( type, material );

		Set( a, "Tint", new Vector3( 0.1f, 0.2f, 0.3f ) );
		Set( a, "RoughnessScale", 1.5f );
		Set( a, "UseMask", false );
		Assert.AreEqual( new Vector3( 0.1f, 0.2f, 0.3f ), Get<Vector3>( b, "Tint" ) );
		Assert.AreEqual( 1.5f, Get<float>( b, "RoughnessScale" ) );
		Assert.IsFalse( Get<bool>( b, "UseMask" ) );

		Set( b, "RoughnessScale", 0.25f );
		Assert.AreEqual( 0.25f, Get<float>( a, "RoughnessScale" ), "and the first reads what the second set" );
	}

	[TestMethod]
	public async Task AnObjectOnAMaterialReadsItsValues()
	{
		var type = await RockType();
		var material = Fresh();
		material.Set( "Tint", new Vector3( 0.7f, 0.6f, 0.5f ) );
		material.Set( "Count", 9 );
		var surface = On( type, material );
		Assert.AreEqual( new Vector3( 0.7f, 0.6f, 0.5f ), Get<Vector3>( surface, "Tint" ), "the material's value, not the field's default" );
		Assert.AreEqual( 9, Get<int>( surface, "Count" ) );

		material.Set( "Tint", new Vector3( 0, 1, 0 ) );
		Assert.AreEqual( new Vector3( 0, 1, 0 ), Get<Vector3>( surface, "Tint" ), "a value set on the material later" );
	}

	[TestMethod]
	public async Task ATextureSetToNullReadsAsTheMaterialsTexture()
	{
		var type = await RockType();
		var material = Fresh();
		var surface = On( type, material );
		Set( surface, "Color", Texture.White );
		Assert.AreSame( Texture.White, Get<Texture>( surface, "Color" ) );

		Set( surface, "Color", null );
		Assert.AreSame( material.GetTexture( "Color" ), Get<Texture>( surface, "Color" ), "what the material still has" );
		Assert.AreSame( Texture.White, Get<Texture>( surface, "Color" ) );
	}

	[TestMethod]
	public async Task IntegersPastFloatsRangeAreExact()
	{
		var type = await RockType();
		var material = Fresh();
		var a = On( type, material );
		var b = On( type, material );
		foreach ( var value in new[] { 16_777_217, -16_777_217, 123_456_789, int.MaxValue, int.MinValue, 0, 7 } )
		{
			Set( a, "Count", value );
			Assert.AreEqual( value, Get<int>( a, "Count" ) );
			Assert.AreEqual( value, Get<int>( b, "Count" ) );
		}

		foreach ( var value in new[] { 4_000_000_001u, uint.MaxValue, 16_777_217u, 3u } )
		{
			Set( a, "Layers", value );
			Assert.AreEqual( value, Get<uint>( b, "Layers" ) );
		}

		// Material.Set by name gives the same exact value
		material.Set( "Count", 16_777_217 );
		Assert.AreEqual( 16_777_217, Get<int>( a, "Count" ) );
		Assert.AreEqual( 16_777_216f, material.GetVector4( "Count" ).x, "shaders read the float nearest it" );
	}

	[TestMethod]
	public async Task ANewMaterialReadsTheDefaults()
	{
		var type = await RockType();
		var surface = Activator.CreateInstance( type );
		Assert.IsNotNull( Get<Material>( surface, "Material" ) );
		Assert.AreEqual( new Vector3( 1, 0.5f, 0.25f ), Get<Vector3>( surface, "Tint" ) );
		Assert.AreEqual( 1f, Get<float>( surface, "RoughnessScale" ) );
		Assert.IsTrue( Get<bool>( surface, "UseMask" ) );
		Assert.AreEqual( 5, Get<int>( surface, "Count" ) );
		Assert.AreEqual( 3u, Get<uint>( surface, "Layers" ) );
	}
}
