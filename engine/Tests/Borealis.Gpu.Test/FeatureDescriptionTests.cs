using Sandbox.ShaderCompiler;

namespace BorealisGpuTests;

/// <summary>
/// The material editor's feature and rule records of FEATURES lines (<see cref="MaterialEditorDescription.DescribeFeatures"/>),
/// as vfx described a <c>.shader</c>'s FEATURES block: ranges, groups, value names, upgrades and rules.
/// </summary>
[TestClass]
public class FeatureDescriptionTests
{
	static string[] Records( string lines ) => MaterialEditorDescription.DescribeFeatures( lines ).Split( '\n', StringSplitOptions.RemoveEmptyEntries );

	/// <summary>A checkbox, a checkbox with a group, and a value list with its group after it.</summary>
	[TestMethod]
	public void FeaturesRead()
	{
		var records = Records( """
			Feature( F_ALPHA_TEST, 0..1 );
			Feature( F_TRANSLUCENT, 0..1, "Translucent" );   // a comment, "with quotes"
			Feature( F_BLEND_MODE, 0..2 ( 0 = "Opaque", 1 = "Translucent", 2 = "Alpha Test" ), "Blend Mode" );
			""" );

		CollectionAssert.AreEqual( new[]
		{
			"feature\tF_ALPHA_TEST\tmin=0\tmax=1\tgroup=\tstrings=\thidden=0\tnewdefault=-1",
			"feature\tF_TRANSLUCENT\tmin=0\tmax=1\tgroup=Translucent\tstrings=\thidden=0\tnewdefault=-1",
			"feature\tF_BLEND_MODE\tmin=0\tmax=2\tgroup=Blend Mode\tstrings=Opaque|Translucent|Alpha Test\thidden=0\tnewdefault=-1",
		}, records );
	}

	/// <summary>Value names with brackets of their own (sky's texture formats) don't end the list early.</summary>
	[TestMethod]
	public void ValueNamesWithBracketsRead()
	{
		var records = Records( """Feature( F_FORMAT, 0..1( 0 = "HDR (float16)", 1 = "RGB (8-bit uncompressed)" ), "Format" );""" );
		Assert.AreEqual( "feature\tF_FORMAT\tmin=0\tmax=1\tgroup=Format\tstrings=HDR (float16)|RGB (8-bit uncompressed)\thidden=0\tnewdefault=-1", records.Single() );
	}

	/// <summary>An upgrade hides its feature and seeds new materials with its value; a second declaration of a feature is ignored.</summary>
	[TestMethod]
	public void UpgradesHideTheirFeature()
	{
		var records = Records( """
			Feature( F_NEW_TEXTURE_PACKING, 0..1 );
			Feature( F_NEW_TEXTURE_PACKING, 0..3, "Again" );
			FeatureUpgrade( F_NEW_TEXTURE_PACKING, 1 );
			""" );

		Assert.AreEqual( "feature\tF_NEW_TEXTURE_PACKING\tmin=0\tmax=1\tgroup=\tstrings=\thidden=1\tnewdefault=1", records.Single() );
	}

	/// <summary>Rules name their declared features (any value but 0 is -1) and carry their message; undeclared ones are left out.</summary>
	[TestMethod]
	public void RulesRead()
	{
		var records = Records( """
			Feature( F_A, 0..1 );
			Feature( F_B, 0..2 );
			FeatureRule( Allow1( F_A, F_B ), "A and B don't mix" );
			FeatureRule( Requires1( F_A, F_B == 2, F_UNDECLARED ), "A needs B at 2" );
			""" );

		CollectionAssert.AreEqual( new[]
		{
			"rule\tAllow1 F_A=-1 F_B=-1\tmessage=A and B don't mix",
			"rule\tRequires1 F_A=-1 F_B=2\tmessage=A needs B at 2",
		}, records.Where( r => r.StartsWith( "rule\t", StringComparison.Ordinal ) ).ToArray() );
	}
}
