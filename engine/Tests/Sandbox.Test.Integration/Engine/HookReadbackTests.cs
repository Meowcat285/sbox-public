using System;
using System.Threading;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A drawing hook's buffer reads follow the same rules whether it runs in a render block (inline) or is recorded in the
/// extract and replayed by the render thread (captured): a write is seen by an asynchronous read after it, and a
/// synchronous read throws in both, since what the hook wrote hasn't run yet.
/// </summary>
[TestClass, DoNotParallelize]
public class HookReadbackTests
{
	// The hook: a write, a synchronous read and an asynchronous one; what the read threw and what the callback got
	sealed class Hook( GpuBuffer<uint> buffer, uint value )
	{
		public Type Thrown;
		public uint[] Read;

		public void Run()
		{
			buffer.SetData( [value, value, value, value] );
			try
			{
				Span<uint> now = stackalloc uint[4];
				buffer.GetData( now );
			}
			catch ( Exception e )
			{
				Thrown = e.GetType();
			}

			buffer.GetDataAsync<uint>( d => Read = d.ToArray() );
		}
	}

	[TestMethod]
	public void InlineAndCapturedHooksReadBackAlike()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisGpuRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		using var buffer = new GpuBuffer<uint>( 4 );
		try
		{
			buffer.SetData( [0u, 0, 0, 0] );

			// Inline: the hook runs in the block
			var inline = new Hook( buffer, 7 );
			using ( Graphics.Scope.CreateOn( borealis ) ) inline.Run();
			WaitFor( borealis, () => inline.Read is not null );

			// Captured: recorded as the extract records a custom object's drawing, then replayed in a block
			var captured = new Hook( buffer, 9 );
			var recording = new DrawRecording();
			var recorder = new RecordingRenderBackend();
			using ( var view = new RecordingFrameView { Into = recording, Facts = new GameDrawExtract.ViewFacts { CubeFace = -1 } } )
			{
				recorder.Begin( recording, new NativeEngine.RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ) );
				try
				{
					using var scope = Graphics.RecordingScope.Create( recorder, view, recording, SceneLayerType.Opaque, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
					captured.Run();
				}
				finally
				{
					recorder.End();
				}
			}

			Assert.IsNull( captured.Read, "nothing read back before the replay" );
			using ( Graphics.Scope.CreateOn( borealis ) ) recording.Replay();
			WaitFor( borealis, () => captured.Read is not null );

			Assert.AreEqual( typeof( NotSupportedException ), inline.Thrown, "a synchronous read in a block throws" );
			Assert.AreEqual( typeof( NotSupportedException ), captured.Thrown, "and in a recorded drawing" );
			CollectionAssert.AreEqual( new uint[] { 7, 7, 7, 7 }, inline.Read, "the callback sees the block's write" );
			CollectionAssert.AreEqual( new uint[] { 9, 9, 9, 9 }, captured.Read, "and the recording's" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	static void WaitFor( BorealisGpuRenderBackend borealis, Func<bool> done )
	{
		for ( int i = 0; i < 200 && !done(); i++ )
		{
			borealis.WaitIdle();
			borealis.PollReadbacks();
			Thread.Sleep( 10 );
		}
	}
}
