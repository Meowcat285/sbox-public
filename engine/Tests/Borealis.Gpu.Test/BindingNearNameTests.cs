using Borealis.Backend;

namespace BorealisGpuTests;

/// <summary>
/// Development builds look for a misspelling among the attributes for each binding given nothing, again whenever the set's
/// names change, which a set rebuilt every frame does every frame. Its name comparison made two strings and the shader's
/// stages and constants were walked through an iterator and a boxed enumerator, so Goblingeddon's UI made 30 MiB of
/// garbage a second in the game window and a gen0 collection every half second. The comparison allocates nothing now and
/// still finds a near name.
/// </summary>
[TestClass]
public class BindingNearNameTests
{
	[TestMethod]
	public void NearNamesIgnoreCaseAndUnderscoresAndAllowTwoLetters()
	{
		Assert.IsTrue( BindingChecks.IsNearName( "g_tColor", "G_TCOLOR" ), "case" );
		Assert.IsTrue( BindingChecks.IsNearName( "ColorTexture", "Color_Texture" ), "underscores" );
		Assert.IsTrue( BindingChecks.IsNearName( "ColorTexture", "ColourTexture" ), "a letter" );
		Assert.IsTrue( BindingChecks.IsNearName( "ColorTexture", "ColrTextre" ), "two letters" );
		Assert.IsFalse( BindingChecks.IsNearName( "ColorTexture", "NormalTexture" ), "another name" );
		Assert.IsFalse( BindingChecks.IsNearName( "ColorTexture", null ) );

		var longName = new string( 'a', 300 );
		Assert.IsTrue( BindingChecks.IsNearName( longName, longName + "b" ), "past the stack buffer" );
	}

	[TestMethod]
	[TestCategory( "Allocations" )]
	public void TheNearNameComparisonAllocatesNothing()
	{
		BindingChecks.IsNearName( "g_tColor", "g_tColour" );
		var before = GC.GetAllocatedBytesForCurrentThread();
		var near = 0;
		for ( int i = 0; i < 1000; i++ )
		{
			if ( BindingChecks.IsNearName( "g_tColor", "g_tColour" ) ) near++;
			if ( BindingChecks.IsNearName( "LightingTexture", "g_flSomething_Else" ) ) near++;
		}

		Assert.AreEqual( 0, GC.GetAllocatedBytesForCurrentThread() - before );
		Assert.AreEqual( 1000, near );
	}
}
