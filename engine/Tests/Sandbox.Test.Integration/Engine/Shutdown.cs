namespace EngineTests;

[TestClass]
public class ShutdownTest
{
	/// <summary>
	/// Shutdown clears global context state (including Surface.All), so after re-initing
	/// we must restore the fallback surface that AssemblyInitialize installed - otherwise
	/// every trace test that happens to run after this class loses all hits.
	/// </summary>
	static void Reinit()
	{
		TestInit.TestAppSystem.Init();

		// Type libraries built before the shutdown belong to the old engine, build fresh ones
		SharedTypeLibrary.Reset();

		if ( Surface.All.Count == 0 )
		{
			Surface.All[0] = new Surface();
		}
	}

	/// <summary>
	/// Shut down and re-init. The engine was already booted once by AssemblyInitialize and is shut
	/// down again by AssemblyCleanup, so this covers repeated cycles; each extra one costs ~8s.
	/// Other tests still need the engine, so it ends initialized.
	/// </summary>
	[TestMethod]
	public void ShutdownAndReinit()
	{
		// With a Borealis.Gpu device (SBOX_TEST_GRAPHICS) on Linux the re-init ends the process: something calls
		// Plat_ExitProcess, which then faults on the command line the shutdown freed, taking every later test with it
		if ( Graphics.IsAvailable && System.OperatingSystem.IsLinux() ) Assert.Inconclusive( "Not with a device on Linux yet: the re-init exits the process" );

		TestInit.TestAppSystem.Shutdown();
		Reinit();
	}
}
