using Borealis.Backend;
using Sandbox.ShaderCompiler;

namespace BorealisGpuTests;

/// <summary>
/// An int field's value from the floats code sets it as (<c>Material.Set( string, int )</c>: the float nearest it, then the
/// rest): <see cref="ConvertedMaterial.IntOf"/> adds them back, so an int past 2^24 and a uint past 2^31 reach the record
/// exactly; a value with no rest, a vector field and a bool read as before.
/// </summary>
[TestClass]
public class MaterialIntValueTests
{
	static MaterialField Field( MaterialFieldKind kind, int components = 1 ) => new( "Count", kind, components, 0, null, null, null, null, false );

	/// <summary>As Material.Set( string, int ) gives it.</summary>
	static float[] Set( int value )
	{
		var nearest = (float)value;
		return [nearest, value - (long)nearest, 0, 0];
	}

	[TestMethod]
	public void IntsAreExact()
	{
		foreach ( var value in new[] { 16_777_217, -16_777_217, 123_456_789, int.MaxValue, int.MinValue, 0, 7 } )
			Assert.AreEqual( value, ConvertedMaterial.IntOf( Field( MaterialFieldKind.Int ), Set( value ), 0 ), value.ToString() );

		foreach ( var value in new[] { 4_000_000_001u, uint.MaxValue, 3u } )
			Assert.AreEqual( value, unchecked((uint)ConvertedMaterial.IntOf( Field( MaterialFieldKind.UInt ), Set( unchecked((int)value) ), 0 )), value.ToString() );
	}

	[TestMethod]
	public void OtherValuesReadAsBefore()
	{
		Assert.AreEqual( 3, ConvertedMaterial.IntOf( Field( MaterialFieldKind.Int ), [2.6f], 0 ), "one float, rounded" );
		Assert.AreEqual( 5, ConvertedMaterial.IntOf( Field( MaterialFieldKind.Int, 2 ), [4, 5, 0, 0], 1 ), "a vector's own component" );
		Assert.AreEqual( 1, ConvertedMaterial.IntOf( Field( MaterialFieldKind.Bool ), [0.5f, 0, 0, 0], 0 ) );
		Assert.AreEqual( 0, ConvertedMaterial.IntOf( Field( MaterialFieldKind.Bool ), [0, 0, 0, 0], 0 ) );
	}
}
