namespace ToolsTests;

[TestClass]
[DoNotParallelize]
public class EngineToolsTest
{
	[TestMethod]
	public void UnavailableNativeEditorRemainsListed()
	{
		const string library = "modeldoc_editor";

		try
		{
			Editor.EngineTools.SetUnavailable( library );

			Assert.IsFalse( Editor.EngineTools.IsAvailable( library ) );
			Assert.IsTrue( Editor.EngineTools.All.Any( x => x.Library == library ) );
		}
		finally
		{
			Editor.EngineTools.SetAvailable( library );
		}
	}

	[TestMethod]
	public void UnavailableNativeEditorHasPlatformAppropriateMessage()
	{
		var expected = System.OperatingSystem.IsWindows()
			? "The native editor library couldn't be loaded."
			: "Native tools aren't supported on non-Windows builds.";

		Assert.AreEqual( expected, Editor.EngineTools.GetUnavailableMessage() );
	}

	[TestMethod]
	public void HammerIsLeftOutOfTheMenusUnlessShown()
	{
		var shown = Editor.EngineTools.ShowHammer;

		try
		{
			Editor.EngineTools.ShowHammer = false;

			Assert.IsFalse( Editor.EngineTools.IsListed( "hammer" ) );
			Assert.IsFalse( Editor.EngineTools.IsListed( "Hammer" ) );
			Assert.IsTrue( Editor.EngineTools.IsListed( "modeldoc_editor" ) );
			Assert.IsFalse( Editor.EngineTools.Listed.Any( x => x.Library == "hammer" ) );
			Assert.AreEqual( Editor.EngineTools.All.Count - 1, Editor.EngineTools.Listed.Count() );

			// Still registered, so -hammer brings it back without anything else changing
			Assert.IsTrue( Editor.EngineTools.All.Any( x => x.Library == "hammer" ) );

			Editor.EngineTools.ShowHammer = true;

			Assert.IsTrue( Editor.EngineTools.IsListed( "hammer" ) );
			Assert.AreEqual( Editor.EngineTools.All.Count, Editor.EngineTools.Listed.Count() );
		}
		finally
		{
			Editor.EngineTools.ShowHammer = shown;
		}
	}

	[TestMethod]
	public void ShowHammerIsAConVarTheToolsAddonCanRead()
	{
		// The tools addon can't see EngineTools, so it reads the ConVar (CreateAsset's New > Map entry)
		if ( ConVarSystem.Find( "editor_hammer" ) is null )
			ConVarSystem.AddAssembly( typeof( Editor.EngineTools ).Assembly, "editor" );

		var shown = Editor.EngineTools.ShowHammer;

		try
		{
			Editor.EngineTools.ShowHammer = false;
			Assert.IsFalse( ConsoleSystem.GetValue( "editor_hammer", "true" ).ToBool() );

			ConsoleSystem.SetValue( "editor_hammer", 1 );
			Assert.IsTrue( Editor.EngineTools.ShowHammer );
			Assert.IsTrue( ConsoleSystem.GetValue( "editor_hammer", "false" ).ToBool() );
		}
		finally
		{
			Editor.EngineTools.ShowHammer = shown;
		}
	}
}
