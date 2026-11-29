using Borealis;
using Borealis.Shadows;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// What each light's shadow came to, for the editor's inspector (<see cref="ShadowReport"/>): its map's resolution and how
/// many maps, or why it has none.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class ShadowReportTests
{
	[TestInitialize]
	public void ResetCache() => ShadowMapper.ResetCache();

	[TestMethod]
	public void EachLightSaysWhatItsShadowCameTo()
	{
		var world = new RenderWorld();
		LightObject Add( LightObject light )
		{
			world.Add( light );
			return light;
		}

		var spot = Add( new LightObject( LightObject.LightKind.Spot, new Transform( new Vector3( 20, 0, 0 ) ) ) { Radius = 80, ConeOuter = 45 } );
		var point = Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 } );
		var tiny = Add( new LightObject( LightObject.LightKind.Spot, new Transform( new Vector3( 900, 0, 0 ) ) ) { Radius = 2, ConeOuter = 45 } );
		var off = Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 30, 0 ) ) ) { Radius = 50, CastShadows = false } );
		var baked = Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, -30, 0 ) ) ) { Radius = 50, Baked = true, BakeIndex = 1 } );
		var lighting = world.Lighting;
		lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( 0, 0, -1 ), Color = Color.White, Shadows = true } );
		lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( 1, 0, -1 ), Color = Color.White } );

		using var system = new RenderSystem();
		CollectAndPrepare( system, world, LookingDownX() );

		Assert.IsTrue( spot.ShadowReport is { Resolution: > 0, Maps: 1, Denied: ShadowDenial.None }, $"spot {spot.ShadowReport}" );
		Assert.IsTrue( point.ShadowReport is { Resolution: > 0, Maps: 6 }, "a point light's cube" );
		Assert.AreEqual( ShadowDenial.TooSmall, tiny.ShadowReport.Denied );
		Assert.AreEqual( 0, tiny.ShadowReport.Resolution );
		Assert.AreEqual( ShadowDenial.Off, off.ShadowReport.Denied );
		Assert.AreEqual( ShadowDenial.Baked, baked.ShadowReport.Denied );
		Assert.IsTrue( lighting.SunShadowReport is { Resolution: > 0, Maps: > 0 }, "the sun's cascades" );
		Assert.IsTrue( lighting.ExtraSunShadowReports[0] is { Resolution: > 0, Maps: 1 }, "an extra sun's one map" );
		Assert.AreEqual( ShadowDenial.Off, lighting.ExtraSunShadowReports[1].Denied );

		// One shadow a view: the light bigger on screen keeps it
		var max = RenderHost.Current.Shadows.MaxShadows;
		RenderHost.Current.Shadows.MaxShadows = 1;
		try
		{
			CollectAndPrepare( system, world, LookingDownX() );
		}
		finally
		{
			RenderHost.Current.Shadows.MaxShadows = max;
		}

		Assert.IsTrue( spot.ShadowReport.Resolution > 0, "the spot fills the screen" );
		Assert.AreEqual( ShadowDenial.Budget, point.ShadowReport.Denied );

		lighting.SunShadows = false;
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( ShadowDenial.Off, lighting.SunShadowReport.Denied );
	}

	/// <summary>
	/// Within a frame a light's best view says: one view's map isn't undone by a smaller one, or by none, from another.
	/// </summary>
	[TestMethod]
	public void ABetterViewInTheSameFrameWins()
	{
		var report = new ShadowReport();
		report.Note( 5, 512, 1, ShadowDenial.None );
		report.Note( 5, 0, 0, ShadowDenial.TooSmall );
		report.Note( 5, 256, 1, ShadowDenial.None );
		Assert.AreEqual( 512, report.Resolution );

		report.Note( 5, 1024, 1, ShadowDenial.None );
		Assert.AreEqual( 1024, report.Resolution );

		report.Note( 6, 0, 0, ShadowDenial.Budget );
		Assert.AreEqual( (0, ShadowDenial.Budget), (report.Resolution, report.Denied), "a new frame starts over" );
	}
}
