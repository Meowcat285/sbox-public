using Borealis.Backend;

namespace BorealisGpuTests;

/// <summary>
/// The one admission budget content uploads share (<see cref="UploadBudget"/>), and what texture streaming admits by video
/// memory (<see cref="TextureStreamer.Admit"/>).
/// </summary>
[TestClass]
public class UploadBudgetTests : GpuTest
{
	const long MiB = 1 << 20;

	/// <summary>
	/// A build growing a texture makes a whole new image beside the one it replaces, so video memory is charged the whole
	/// image until it's made, not what it adds to the resident bytes: charged the difference, a build of 8 MiB over a 2 MiB
	/// image left 4 MiB of a 10 MiB room for more growth, and the two overran it by the 2 MiB still held.
	/// </summary>
	[TestMethod]
	public void GrowthIsChargedItsWholeImage()
	{
		var (_, videoGrow, budgetGrow) = TextureStreamer.Admit( videoRoom: 10 * MiB, growMargin: 0, unmade: 8 * MiB, returning: 2 * MiB, budgetLeft: long.MaxValue / 4, budgetMargin: 0, growing: 6 * MiB, shrinking: 0 );
		Assert.AreEqual( 2 * MiB, videoGrow );
		Assert.IsTrue( budgetGrow > videoGrow, "no texture budget: video memory is what limits" );
	}

	/// <summary>
	/// The texture budget (<see cref="BackendDevice.TextureBudgetBytes"/>) is of resident bytes: a build is charged what it adds
	/// to them, so a texture that fits the budget once swapped in can still grow into it.
	/// </summary>
	[TestMethod]
	public void TextureBudgetIsChargedResidentBytes()
	{
		var (_, _, budgetGrow) = TextureStreamer.Admit( videoRoom: 1024 * MiB, growMargin: 0, unmade: 8 * MiB, returning: 2 * MiB, budgetLeft: 10 * MiB, budgetMargin: 0, growing: 6 * MiB, shrinking: 0 );
		Assert.AreEqual( 4 * MiB, budgetGrow );
	}

	/// <summary>
	/// Memory on its way back (images replacements replace, what's retiring) keeps mips from being given back for room that's
	/// coming anyway, but isn't room to grow into until it's free.
	/// </summary>
	[TestMethod]
	public void ReturningMemoryHoldsGiveBackButNotGrowth()
	{
		var (available, videoGrow, _) = TextureStreamer.Admit( videoRoom: -4 * MiB, growMargin: 0, unmade: 0, returning: 6 * MiB, budgetLeft: long.MaxValue / 4, budgetMargin: 0, growing: 0, shrinking: 0 );
		Assert.AreEqual( 2 * MiB, available, "nothing given back: 6 MiB is coming back for a 4 MiB shortfall" );
		Assert.IsTrue( videoGrow < 0, "and nothing grows meanwhile" );
	}

	/// <summary>
	/// Each use uploads up to its share of the frame, the frame's bytes (<see cref="UploadBudget.FrameBytes"/>) cap them
	/// together, and a new frame starts with nothing spent; frames a use spent its whole share in are counted.
	/// </summary>
	[TestMethod]
	public void UsesShareTheFrame()
	{
		var budget = new UploadBudget( Device );
		budget.BeginFrame();
		budget.SetShare( UploadUse.Models, 32 * MiB );
		budget.SetShare( UploadUse.Textures, 16 * MiB );
		Assert.AreEqual( 32 * MiB, budget.Room( UploadUse.Models ) );
		Assert.AreEqual( 0, budget.Room( UploadUse.Meshlets ), "a use with no share uploads nothing" );

		budget.Charge( UploadUse.Textures, 20 * MiB );
		Assert.AreEqual( 0, budget.Room( UploadUse.Textures ), "past its share" );
		Assert.AreEqual( 28 * MiB, budget.Room( UploadUse.Models ), "the frame's 48 MiB less the 20 spent" );

		budget.FrameBytes = 24 * MiB;
		budget.SetShare( UploadUse.Models, 32 * MiB );
		Assert.AreEqual( 4 * MiB, budget.Room( UploadUse.Models ), "a frame's bytes cap the uses together" );

		budget.BeginFrame();
		Assert.AreEqual( 1, budget.FramesAtShare( UploadUse.Textures ) );
		Assert.AreEqual( 0, budget.FramesAtShare( UploadUse.Models ) );
		Assert.AreEqual( 16 * MiB, budget.Room( UploadUse.Textures ) );
		Assert.AreEqual( 20 * MiB, budget.Uploaded( UploadUse.Textures ) );
		Assert.AreEqual( 20 * MiB, budget.StagingBytes, "last frame's bytes may still be read by the GPU" );
	}
}
