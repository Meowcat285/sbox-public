using NativeEngine;
using System;
using System.Collections.Generic;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A game custom object's recordings are kept per view of a camera (<see cref="GameDrawExtract"/>): a reflection drawn with the
/// camera replays its own recording, not the camera's; a view nothing recorded for draws nothing and counts a miss, unless the
/// object's drawing is view-independent. And the dev tools don't change which thread draws the frame.
/// </summary>
[TestClass, DoNotParallelize]
public class CustomDrawViewTests
{
	sealed class ViewDependent( SceneWorld world ) : SceneCustomObject( world )
	{
		public Material Material;
		public readonly Vertex[] Vertices = new Vertex[3];

		// One draw in a narrow view (a reflection's half-size target), two in a wide one
		public override void RenderSceneObject()
		{
			var draws = Graphics.Viewport.Width > 40 ? 2 : 1;
			for ( int i = 0; i < draws; i++ ) Graphics.Draw( Vertices.AsSpan(), 3, Material );
		}
	}

	// Draw the object as a frame draws it in a view of camera: its drawing run (inline), or its recording replayed (on the
	// render thread), into a recording that shows what was drawn
	static int DrawIn( SceneCustomObject custom, RenderAttributes camera, int viewHash, int width, bool onRenderThread )
	{
		var into = new DrawRecording();
		var backend = new RecordingRenderBackend();
		using var view = new RecordingFrameView { Into = into, Facts = new GameDrawExtract.ViewFacts { CubeFace = -1, PostProcessEnabled = true } };
		backend.Begin( into, new RenderViewport( new Rect( 0, 0, width, width ), 0, 1 ) );
		RenderSync.MarkRenderThread( onRenderThread );
		try
		{
			using var scope = Graphics.RecordingScope.Create( backend, view, into, SceneLayerType.Opaque, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
			using var drawing = GameDrawExtract.DrawingFor( camera, viewHash, overlay: false );
			custom.RenderInternal();
		}
		finally
		{
			RenderSync.MarkRenderThread( false );
			backend.End();
		}

		return into.Count;
	}

	[TestMethod]
	public void EachViewOfACameraReplaysItsOwnRecording()
	{
		ThreadSafe.MarkMainThread();
		var world = new SceneWorld();
		try
		{
			var custom = new ViewDependent( world ) { Material = Material.Load( "materials/dev/primary_white.vmat" ) };
			custom.Flags.IsOpaque = true;
			custom.Flags.IsTranslucent = false;

			using var camera = new SceneCamera( "views" ) { World = world, Position = new Vector3( -100, 0, 0 ) };
			var cameras = new List<SceneCamera> { camera };
			var key = camera.Attributes;
			var main = camera.MainView.ViewHash;
			const int reflection = 0x7e1f;
			const int unseen = 0x5ee;

			// New: drawn on the main thread, which teaches the extract the camera's view and its reflection
			GameDrawExtract.Extract( cameras, record: true );
			Assert.AreEqual( "a new custom object", GameDrawExtract.NotCovered );
			GameDrawExtract.Learning( true );
			try
			{
				Assert.AreEqual( 2, DrawIn( custom, key, main, 64, false ) );
				Assert.AreEqual( 1, DrawIn( custom, key, reflection, 32, false ) );
			}
			finally
			{
				GameDrawExtract.Learning( false );
			}

			// Recorded for both, then drawn on the render thread
			GameDrawExtract.Extract( cameras, record: true );
			Assert.IsNull( GameDrawExtract.NotCovered );
			var misses = GameDrawExtract.Misses;
			Assert.AreEqual( 2, DrawIn( custom, key, main, 64, true ), "the camera's view replays its recording" );
			Assert.AreEqual( 1, DrawIn( custom, key, reflection, 32, true ), "the reflection replays its own, not the camera's" );
			Assert.AreEqual( misses, GameDrawExtract.Misses );

			// A view of the camera nothing recorded for draws nothing, and says so
			Assert.AreEqual( 0, DrawIn( custom, key, unseen, 64, true ), "no other view's recording for a view-dependent drawing" );
			Assert.AreEqual( misses + 1, GameDrawExtract.Misses );

			// Recorded from the next extract
			GameDrawExtract.Extract( cameras, record: true );
			Assert.AreEqual( 2, DrawIn( custom, key, unseen, 64, true ), "recorded for it after it asked" );

			// A view-independent drawing may replay another view's recording meanwhile
			custom.ViewIndependent = true;
			Assert.IsTrue( DrawIn( custom, key, 0x0dd, 64, true ) > 0, "a view-independent drawing replays another view's" );
		}
		finally
		{
			GameDrawExtract.Extract( new List<SceneCamera>(), record: false );
			world.Delete();
		}
	}

	/// <summary>Opening the dev tools leaves the frame on the render thread: inspecting an effect runs the path players run.</summary>
	[TestMethod]
	public void DevToolsDontMoveTheFrameToTheMainThread()
	{
		if ( !BorealisGpuFrameThread.Draws ) Assert.Inconclusive( "the render thread is off in this process" );

		var isOpen = typeof( Sandbox.Diagnostics.DevTools ).GetProperty( "IsOpen", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );
		var was = (bool)isOpen.GetValue( null );
		try
		{
			isOpen.SetValue( null, true );
			Assert.IsNull( Sandbox.Engine.GameWindow.DrawsHereAnyway(), "the dev tools don't draw the frame on the main thread" );
		}
		finally
		{
			isOpen.SetValue( null, was );
		}
	}
}
