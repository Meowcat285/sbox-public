using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Source2.Shaders;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// Raw buffer slots (binding 63) are handed out while earlier work that binds the table is in flight, and while a list
/// that bound it is recording (geometry pages grow mid-frame): legal on every device Borealis.Gpu admits, and what the
/// list records after reads the new slot. A device without update-after-bind for storage buffers gets the fallback as
/// it's made: buffer bindings that update while unused, a list binding the table again once a slot is written, and a
/// retired buffer's slot pointed back at the default buffer. Checked by the validation layer (required: these are
/// inconclusive without it) and by what a shader reads through each slot, on a device made as one without the feature and
/// on the device as it is. Validation counts a submission in flight until the host sees it finish, so registering before
/// waiting is registering while it's pending.
/// </summary>
[TestClass]
public class BindlessBufferTests
{
	// Stores the first word of raw buffer BufferIndex at word Slot of Output
	const string ReadsRawBuffer = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		ByteAddressBuffer g_bindless_VertexBuffers[] EXTERNAL_DESC_SET( t, g_globalLateBoundBindlessSet, 17 );
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		int BufferIndex < Attribute( "BufferIndex" ); >;
		int Slot < Attribute( "Slot" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store( Slot * 4, g_bindless_VertexBuffers[ BufferIndex ].Load( 0 ) );
		}
		#endif
		""";

	[TestMethod]
	[TestCategory( "Slow" )]
	public void RawBuffersRegisterWhileWorkIsInFlightWithoutUpdateAfterBind() => RegisterWhileInFlight( false );

	[TestMethod]
	[TestCategory( "Slow" )]
	public void RawBuffersRegisterWhileWorkIsInFlight() => RegisterWhileInFlight( true );

	static void RegisterWhileInFlight( bool updateAfterBind )
	{
		var messages = new List<DeviceMessage>();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-raw-buffers-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			using var device = Create( updateAfterBind, messages );
			if ( !device.ValidationEnabled ) Missing.Gpu( "The validation layer isn't installed: these checks are the layer's" );
			if ( !updateAfterBind ) Assert.IsFalse( device.Bindless.BuffersUpdateAfterBind, "made as a device without the feature" );

			File.WriteAllText( Path.Combine( folder, "shaders", "reads_raw_buffer_test.shader" ), ReadsRawBuffer );
			using var backend = new BackendDevice( device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/reads_raw_buffer_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			var buffers = new List<BufferHandle>();
			BufferHandle Holding( uint value )
			{
				var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = $"Holds 0x{value:X}" } );
				device.WriteBuffer<uint>( buffer, [value] );
				buffers.Add( buffer );
				return buffer;
			}

			var output = device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
			device.WriteBuffer<uint>( output, new uint[16] );

			void Read( GraphicsContext context, int slot, int index )
			{
				var attributes = new ShaderAttributes();
				attributes.Set( "Output", output );
				attributes.Set( "BufferIndex", index );
				attributes.Set( "Slot", slot );
				Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ) );
			}

			// A buffer retired before any of this: its slot, not yet handed out again, reads the default buffer's zeros
			var retired = Holding( 0xDEAD );
			var retiredSlot = device.BindlessIndex( retired );
			device.Destroy( retired );
			buffers.Remove( retired );
			device.WaitIdle();
			device.BeginFrame();
			var before = device.BeginCommandList( QueueType.Graphics, "Reads a retired slot" );
			var beforeContext = new GraphicsContext( device, drawer, before );
			Read( beforeContext, 4, retiredSlot );
			device.Wait( device.Submit( before ) );
			beforeContext.Release();

			// Earlier work that binds the table, submitted and not waited for
			var x = device.BindlessIndex( Holding( 0x1111 ) );
			var first = device.BeginCommandList( QueueType.Graphics, "Binds the table" );
			var firstContext = new GraphicsContext( device, drawer, first );
			Read( firstContext, 0, x );
			var pending = device.Submit( first );

			// Registered while it's in flight
			var y = device.BindlessIndex( Holding( 0x2222 ) );

			// And while a list that bound the table records, between two dispatches of the same pipeline
			var second = device.BeginCommandList( QueueType.Graphics, "Registers mid-list" );
			var context = new GraphicsContext( device, drawer, second );
			Read( context, 1, x );
			var z = device.BindlessIndex( Holding( 0x3333 ) );
			Read( context, 2, z );
			Read( context, 3, y );

			var readback = device.CreateBuffer( new BufferInfo { Size = 64, Memory = MemoryLocation.Readback, Name = "Output readback" } );
			context.CopyToReadback( output, 0, readback, 64 );
			device.Wait( device.Submit( second ) );
			device.Wait( pending );
			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( device.Map( readback ).ToArray() ).ToArray();
			Assert.AreEqual( 0x1111u, words[0], "the first list read its buffer" );
			Assert.AreEqual( 0x1111u, words[1], "before the mid-list registration" );
			Assert.AreEqual( 0x3333u, words[2], "a slot written after the table was bound in this list, read by the next dispatch" );
			Assert.AreEqual( 0x2222u, words[3], "a slot written while earlier work was pending" );
			Assert.AreEqual( 0u, words[4], "a retired buffer's slot reads the default buffer, not the destroyed one's 0xDEAD" );

			firstContext.Release();
			context.Release();
			device.WaitIdle();
			device.Destroy( readback );
			device.Destroy( output );
			foreach ( var buffer in buffers ) device.Destroy( buffer );
		}
		finally
		{
			Directory.Delete( folder, true );
		}

		string[] errors;
		lock ( messages ) errors = messages.Where( m => m.Severity == MessageSeverity.Error ).Select( m => $"{m.Id}: {m.Text}" ).ToArray();
		Assert.AreEqual( 0, errors.Length, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A device whose update-after-bind limits can't hold the bindless set's fixed layout isn't admitted, whether or not it
	/// updates storage buffers after bind: its 1,024 raw buffers and two single buffers, and the 2,048 samplers the shaders
	/// declare. Adapters were admitted on their feature bits alone.
	/// </summary>
	[TestMethod]
	public void AdaptersBelowTheBindlessLimitsAreRefused()
	{
		var roomy = new Borealis.Gpu.Vulkan.VkPhysicalDeviceDescriptorIndexingProperties
		{
			maxPerStageDescriptorUpdateAfterBindStorageBuffers = 1 << 20,
			maxDescriptorSetUpdateAfterBindStorageBuffers = 1 << 20,
			maxPerStageDescriptorUpdateAfterBindSamplers = 1 << 20,
			maxDescriptorSetUpdateAfterBindSamplers = 1 << 20,
		};
		Assert.IsNull( Device.BindlessLimitProblem( roomy ) );
		Assert.IsNull( Device.BindlessLimitProblem( roomy with { maxPerStageDescriptorUpdateAfterBindStorageBuffers = BindlessTable.BufferCount + 2 } ), "exactly enough" );
		StringAssert.Contains( Device.BindlessLimitProblem( roomy with { maxPerStageDescriptorUpdateAfterBindStorageBuffers = 1025 } ), "storage buffers" );
		StringAssert.Contains( Device.BindlessLimitProblem( roomy with { maxDescriptorSetUpdateAfterBindStorageBuffers = 512 } ), "storage buffers" );
		StringAssert.Contains( Device.BindlessLimitProblem( roomy with { maxDescriptorSetUpdateAfterBindSamplers = 1024 } ), "samplers" );
	}

	static Device Create( bool updateAfterBind, List<DeviceMessage> messages )
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		try
		{
			return Device.Create( new DeviceOptions
			{
				ApplicationName = "Borealis.Gpu.Test",
				Validation = true,
				Presentation = false,
				StorageBufferUpdateAfterBind = updateAfterBind,
				Message = m =>
				{
					lock ( messages ) messages.Add( m );
				},
			} );
		}
		catch ( GpuException e )
		{
			Missing.Gpu( e.Message );
			return null;
		}
	}
}
