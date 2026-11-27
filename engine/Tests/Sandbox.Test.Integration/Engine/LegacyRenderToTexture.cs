namespace EngineTests;

/// <summary>
/// The obsolete <see cref="Graphics.RenderToTexture(SceneCamera, Texture)"/> games still call for minimaps, security cameras
/// and thumbnails renders as <c>CameraComponent.RenderToTexture</c> does; it returned false
/// and drew nothing.
/// </summary>
[TestClass]
public class LegacyRenderToTextureTest
{
#pragma warning disable CS0618 // The obsolete entry point is what's tested

	[TestMethod]
	public void NothingToRenderOrNothingToRenderIntoIsFalse()
	{
		var world = new SceneWorld();
		try
		{
			using var camera = new SceneCamera( "legacy" ) { World = world };
			Assert.IsFalse( Graphics.RenderToTexture( null, null ) );
			Assert.IsFalse( Graphics.RenderToTexture( camera, null ) );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void ComponentsCameraRendersThroughItsComponent()
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();
		var camera = scene.CreateObject().Components.Create<CameraComponent>();

		try
		{
			Assert.IsTrue( Graphics.RenderToTexture( camera.SceneCamera, color ) );
			Assert.IsTrue( color.DrawnByView, "the target received the camera's view" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	[TestMethod]
	public void SceneCameraOfItsOwnRendersItsWorld()
	{
		TestGraphics.Require();
		var world = new SceneWorld();
		try
		{
			using var camera = new SceneCamera( "legacy" ) { World = world, BackgroundColor = Color.Red, ClearFlags = ClearFlags.All };
			using var color = Texture.CreateRenderTarget().WithSize( 32, 32 ).WithFormat( ImageFormat.RGBA8888 ).Create();

			Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
			Assert.IsTrue( color.DrawnByView, "the target received the camera's view" );
		}
		finally
		{
			world.Delete();
		}
	}

#pragma warning restore CS0618
}
