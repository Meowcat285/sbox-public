using Sandbox.Rendering;
using Sandbox.UI;
using System.Collections.Generic;

namespace BorealisTests;

/// <summary>
/// A scene panel's replaced targets (<see cref="ScenePanel.RetiredTargets"/>) are disposed once no frame handed over draws
/// with them any more.
/// </summary>
[TestClass, DoNotParallelize]
public class ScenePanelTargetTests
{
	sealed class Target : System.IDisposable
	{
		public bool Disposed;
		public void Dispose() => Disposed = true;
	}

	/// <summary>
	/// A panel resized while the render thread draws the frame handed over before keeps its old target until a later frame
	/// is handed over; resized again and again, each old one goes as the frame that drew it is done, while the new one renders.
	/// </summary>
	[TestMethod]
#pragma warning disable CA2000 // the targets are what's disposed, by what's tested
	public void RepeatedResizesRetireOldTargets()
	{
		var drawing = RenderSync.RenderThreadDrawing;
		try
		{
			var retired = new ScenePanel.RetiredTargets();

			RenderSync.RenderThreadDrawing = false;
			var first = new Target();
			retired.Add( first );
			Assert.IsTrue( first.Disposed, "no frame drawing: disposed at once" );

			RenderSync.RenderThreadDrawing = true;
			var targets = new List<Target>();
			for ( int i = 0; i < 4; i++ )
			{
				// Resized in the game's update while the frame handed over draws the panel with the old target
				var old = new Target();
				targets.Add( old );
				retired.Add( old );
				Assert.IsFalse( old.Disposed, $"resize {i}: the frame drawing may still draw it" );
				Assert.AreEqual( 1, retired.Count, $"resize {i}: only the latest waits" );

				// The next output joins that frame and hands the next over, drawing the new target
				RenderSync.HandOver();
				retired.Dispose();
				Assert.IsTrue( old.Disposed, $"resize {i}: the frame that drew it is done" );
				Assert.AreEqual( 0, retired.Count );
			}

			var last = new Target();
			retired.Add( last );
			retired.Dispose( all: true );
			Assert.IsTrue( last.Disposed, "every one goes with the panel" );
		}
		finally
		{
			RenderSync.RenderThreadDrawing = drawing;
		}
	}
#pragma warning restore CA2000
}
