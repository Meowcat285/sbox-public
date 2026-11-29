using System;
using System.Collections.Generic;
using Sandbox.Rendering;

namespace BorealisTests;

/// <summary>
/// A view's stage plan (<see cref="StagePlan"/>): the order its steps run in, the colour they write, what they read, and what
/// the output copy takes from post processing, which lives in the plan rather than on the recording thread.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StagePlanTests
{
	/// <summary>A camera's stages as the plan asks about them: the camera's post processing layers and lists by stage.</summary>
	sealed class Contents : IStageContents
	{
		public readonly PostProcessLayers Layers = new();
		public readonly Dictionary<Stage, CommandList> Lists = new();

		public bool DrawsAt( Stage stage, StagePlan plan ) => Lists.ContainsKey( stage ) || Layers.DrawsAt( stage, plan );

		public StageInputs InputsAt( Stage stage, StagePlan plan )
			=> Layers.InputsAt( stage, plan ) | (Lists.TryGetValue( stage, out var list ) ? list.Inputs : StageInputs.None);

		public PostProcessLayer DeferredTonemap( bool allowed ) => Layers.DeferTonemap( allowed );

		public PostProcessLayer OutputRun( bool allowed ) => Layers.OutputRun( allowed );
	}

	static readonly StagePlan.OutputSetup Window = new() { Frame = true, UI = true, Encode = true, CopyFits = true };

	static string[] Names( ReadOnlySpan<StageStep> steps )
	{
		var names = new string[steps.Length];
		for ( var i = 0; i < steps.Length; i++ ) names[i] = steps[i].Name;
		return names;
	}

	static StageStep Step( StagePlan plan, Stage stage )
	{
		foreach ( var step in plan.Steps )
			if ( step.Kind == StageStepKind.Stage && step.Stage == stage ) return step;
		throw new AssertFailedException( $"No {stage} step" );
	}

	/// <summary>
	/// A standard effect's layer as <see cref="PostProcessLayers.FoldUberLayers"/> leaves the head of a run: drawing the run's
	/// effects with a list of its own (here one that doesn't run: these tests draw nothing).
	/// </summary>
	static PostProcessLayer Uber( PostProcessLayers layers, Stage stage, UberPostEffect effect )
	{
		var layer = layers.CreateLayer( stage );
		layer.Uber = effect;
		layer.UberRun = effect;
		layer.UberAttributes = RenderAttributes.ForRecording();
		layer.CommandList = new CommandList( effect.ToString() ) { Enabled = false };
		return layer;
	}

	/// <summary>
	/// The order the bridge runs a view's steps in after its scene, as the plan gives them both to it and to the dev tools.
	/// </summary>
	[TestMethod]
	public void StepsRunInTheBridgesOrder()
	{
		var plan = new StagePlan();
		var contents = new Contents();
		plan.ResolveFrame( new StagePlan.FrameSetup { Upscaling = true, Exposure = true }, contents );
		plan.ResolveOutput( Window with { EarlyUI = true, Overlays = true }, contents );

		CollectionAssert.AreEqual( new[]
		{
			"AfterDepthPrepass", "AfterOpaque", "AfterSkybox",
			"AfterTransparent", "AfterViewmodel", "Upscale", "BeforePostProcess", "Exposure", "Tonemapping", "ReactiveMask",
			"OutputCopy", "EarlyUI", "AfterPostProcess", "Overlays", "UI", "AfterUI",
		}, Names( plan.Steps ) );

		foreach ( var step in plan.Steps )
		{
			var section = step.Kind == StageStepKind.Stage && step.Stage <= Stage.AfterSkybox ? StageSection.Scene
				: Array.IndexOf( Names( plan.Steps ), step.Name ) < Array.IndexOf( Names( plan.Steps ), "OutputCopy" ) ? StageSection.Frame : StageSection.Output;
			Assert.AreEqual( section, step.Section, step.Name );
		}

		Assert.AreEqual( StageColour.LinearHdr, Step( plan, Stage.Tonemapping ).Colour );
		Assert.AreEqual( StageColour.Linear, Step( plan, Stage.AfterPostProcess ).Colour, "post processing over an 8-bit output is written through its sRGB view" );
		Assert.AreEqual( StageColour.Gamma, Step( plan, Stage.UI ).Colour );
		Assert.AreEqual( StageColour.Linear, Step( plan, Stage.AfterUI ).Colour );
		Assert.IsFalse( plan.Steps[9].Runs, "the reactive mask's debug view is off" );
	}

	/// <summary>
	/// EarlyUI's migration rule: it keeps drawing where shipped games have always seen it, over the output copy (after bloom,
	/// exposure and the tonemap) and before AfterPostProcess, gamma-encoded; and while it draws, the output copy doesn't take
	/// AfterPostProcess's first run, which must draw over it.
	/// </summary>
	[TestMethod]
	public void EarlyUIDrawsOverTheOutputCopyBeforeAfterPostProcess()
	{
		var contents = new Contents();
		var grade = Uber( contents.Layers, Stage.AfterPostProcess, UberPostEffect.ColorAdjustments );
		contents.Lists[Stage.EarlyUI] = new CommandList( "early ui" );

		var plan = new StagePlan();
		plan.ResolveFrame( default, contents );
		plan.ResolveOutput( Window with { EarlyUI = true }, contents );

		var names = Names( plan.Steps );
		Assert.IsTrue( Array.IndexOf( names, "Tonemapping" ) < Array.IndexOf( names, "OutputCopy" ) );
		Assert.AreEqual( Array.IndexOf( names, "OutputCopy" ) + 1, Array.IndexOf( names, "EarlyUI" ), "EarlyUI draws right over the output copy" );
		Assert.AreEqual( Array.IndexOf( names, "EarlyUI" ) + 1, Array.IndexOf( names, "AfterPostProcess" ) );

		var early = Step( plan, Stage.EarlyUI );
		Assert.IsTrue( early.Runs && early.Draws );
		Assert.AreEqual( StageSection.Output, early.Section );
		Assert.AreEqual( StageColour.Gamma, early.Colour, "EarlyUI blends in gamma space like the UI" );
		Assert.AreEqual( StagePlan.EarlyUIRule, early.Why );
		Assert.IsNull( plan.OutputRun, "the grade draws over the early UI, so the copy doesn't take it" );
		Assert.IsTrue( Step( plan, Stage.AfterPostProcess ).Draws );

		// Without anything at EarlyUI the copy takes the run, and the stage has nothing left to draw
		plan.ResolveOutput( Window, contents );
		Assert.AreSame( grade, plan.OutputRun );
		Assert.IsFalse( Step( plan, Stage.EarlyUI ).Runs );
		Assert.IsFalse( Step( plan, Stage.AfterPostProcess ).Draws );
	}

	/// <summary>
	/// What the output copy takes lives in each view's plan: two views of the same camera's layers, drawn in turn on one thread
	/// (or at once on two), each skip only what their own copy draws.
	/// </summary>
	[TestMethod]
	public void OutputFusionIsHeldByEachViewsPlan()
	{
		var contents = new Contents();
		var tonemap = Uber( contents.Layers, Stage.Tonemapping, UberPostEffect.Tonemap );

		var fused = new StagePlan();
		fused.ResolveFrame( new StagePlan.FrameSetup { FoldTonemap = true }, contents );
		var unfused = new StagePlan();
		unfused.ResolveFrame( new StagePlan.FrameSetup { FoldTonemap = false }, contents );

		Assert.AreSame( tonemap, fused.OutputTonemap );
		Assert.IsNull( unfused.OutputTonemap );
		Assert.IsFalse( contents.Layers.DrawsAt( Stage.Tonemapping, fused ), "the fused view's stage leaves the tonemap to its copy" );
		Assert.IsTrue( contents.Layers.DrawsAt( Stage.Tonemapping, unfused ), "the other view still tonemaps in its stage" );
		Assert.AreEqual( "tonemap drawn by the output copy", Step( fused, Stage.Tonemapping ).Why );

		// A frame that was never output (rendered unseen) leaves nothing behind: its next plan decides again
		fused.ResolveFrame( new StagePlan.FrameSetup { FoldTonemap = false }, contents );
		Assert.IsNull( fused.OutputTonemap );
		Assert.IsTrue( contents.Layers.DrawsAt( Stage.Tonemapping, fused ) );
	}

	/// <summary>
	/// A folded layer, left with no command list of its own, doesn't make its stage look drawn (DrawsAt checked only the skip
	/// flags before).
	/// </summary>
	[TestMethod]
	public void AFoldedLayerDoesNotDraw()
	{
		var layers = new PostProcessLayers();
		var folded = layers.CreateLayer( Stage.BeforePostProcess );
		folded.Uber = UberPostEffect.Vignette;
		Assert.IsNull( folded.CommandList );
		Assert.IsFalse( layers.DrawsAt( Stage.BeforePostProcess ) );
		Assert.AreEqual( StageInputs.None, layers.InputsAt( Stage.BeforePostProcess ) );
	}

	/// <summary>
	/// A list's inputs come from what it records: a colour grab and attributes read the colour alone, a draw whose reads can't
	/// be told reads everything, and a blit uses depth until its material is seen not to.
	/// </summary>
	[TestMethod]
	public void CommandListInputsFollowWhatTheyRecord()
	{
		var list = new CommandList( "colour only" );
		list.Attributes.Set( "Strength", 0.5f );
		list.Attributes.GrabFrameTexture( "ColorBuffer" );
		list.Clear( Color.Black, clearColor: true, clearDepth: false, clearStencil: false );
		Assert.AreEqual( StageInputs.Color, list.Inputs );

		list.Attributes.GrabDepthTexture( "DepthBuffer" );
		Assert.AreEqual( StageInputs.Color | StageInputs.Depth, list.Inputs );

		list.Reset();
		Assert.AreEqual( StageInputs.None, list.Inputs, "a reset list reads nothing" );

		list.Blit( null );
		Assert.AreEqual( StageInputs.Depth, list.Inputs, "a blit whose material hasn't drawn yet may test depth" );

		list.Reset();
		list.InsertList( new CommandList( "other" ) );
		Assert.AreEqual( StageInputs.Unknown, list.Inputs, "what an inserted list reads isn't known when it's recorded" );

		list.Enabled = false;
		Assert.AreEqual( StageInputs.None, list.Inputs, "a disabled list doesn't run" );
	}

	/// <summary>
	/// A colour-only effect keeps neither depth nor normals alive: the frame block's inputs (which decide a multisampled frame's
	/// depth resolve) and the layers' inputs (which decide <c>NeedsDepthNormals</c>) leave them out; an effect that draws
	/// geometry keeps both.
	/// </summary>
	[TestMethod]
	public void AColourOnlyEffectReadsNoDepthOrNormals()
	{
		var contents = new Contents();
		var tint = contents.Layers.CreateLayer( Stage.BeforePostProcess );
		tint.CommandList = new CommandList( "tint" );
		tint.CommandList.Attributes.GrabFrameTexture( "ColorBuffer" );

		var plan = new StagePlan();
		plan.ResolveFrame( default, contents );
		Assert.AreEqual( StageInputs.Color, plan.FrameInputs );
		Assert.AreEqual( StageInputs.Color, Step( plan, Stage.BeforePostProcess ).Inputs );
		Assert.AreEqual( StageInputs.None, contents.Layers.Inputs & (StageInputs.Depth | StageInputs.Normals) );

		var outline = contents.Layers.CreateLayer( Stage.AfterTransparent );
		outline.CommandList = new CommandList( "outline" );
		outline.CommandList.InsertList( new CommandList( "models" ) );
		plan.ResolveFrame( default, contents );
		Assert.AreEqual( StageInputs.Unknown, plan.FrameInputs & StageInputs.Unknown );
		Assert.AreNotEqual( StageInputs.None, contents.Layers.Inputs & StageInputs.Normals );
	}
}
