using Sandbox.Rendering;

namespace Sandbox;

public abstract partial class Component
{
	/// <summary>
	/// Allows scene systems to react to render threads
	/// </summary>
	internal interface IRenderThread
	{
		void OnRenderStage( CameraComponent camera, Stage stage );

		/// <summary>
		/// Whether <see cref="OnRenderStage"/> may draw at <paramref name="stage"/> for <paramref name="camera"/> this frame. On the
		/// render thread, before the stage; a stage nothing draws at isn't run (<see cref="SkippedStage"/> instead).
		/// </summary>
		bool DrawsAt( CameraComponent camera, Stage stage ) => true;

		/// <summary>What running <paramref name="stage"/> with nothing to draw would have left done, when it isn't run.</summary>
		void SkippedStage( CameraComponent camera, Stage stage ) { }
	}
}
