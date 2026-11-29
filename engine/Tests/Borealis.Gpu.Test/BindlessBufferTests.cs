using Borealis.Gpu;
using System.Runtime.InteropServices;

namespace BorealisGpuTests;

/// <summary>
/// Raw buffer slots (binding 63) are handed out while earlier work that binds the table is still pending, and while a list
/// that bound it is recording (geometry pages grow mid-frame): legal on every device Borealis.Gpu admits. A device without
/// update-after-bind for storage buffers gets the fallback as it's made, buffer bindings that update while unused; with
/// only partially bound, each such write was an error while a list was pending and invalidated the lists that had the
/// table bound. Checked by the validation layer, on a device made as one without the feature and on the device as it is.
/// </summary>
[TestClass]
public class BindlessBufferTests
{
	[StructLayout( LayoutKind.Sequential )]
	struct SlotConstants
	{
		public uint Target, First, Second, Third;
	}

	[TestMethod]
	public void RawBuffersRegisterWhileWorkIsInFlightWithoutUpdateAfterBind() => RegisterWhileInFlight( false );

	[TestMethod]
	public void RawBuffersRegisterWhileWorkIsInFlight() => RegisterWhileInFlight( true );

	static void RegisterWhileInFlight( bool updateAfterBind )
	{
		var messages = new List<DeviceMessage>();
		using var device = Create( updateAfterBind, messages );
		var buffers = new List<BufferHandle>();
		{
			if ( !updateAfterBind ) Assert.IsFalse( device.Bindless.BuffersUpdateAfterBind, "made as a device without the feature" );

			var info = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Slots target" );
			info.Usage |= TextureUsage.Storage;
			var target = device.CreateTexture( info );
			var shader = device.CreateShader( LoadShader( "slots.cs.spv" ), "slots" );
			var pipeline = device.CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs" } );
			var constants = new SlotConstants { Target = (uint)device.StorageIndex( target ) };

			BufferHandle Register( string name )
			{
				var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage, Name = name } );
				buffers.Add( buffer );
				Assert.IsTrue( device.BindlessIndex( buffer ) >= 0 );
				return buffer;
			}

			// Earlier work that binds the table, submitted and not waited for
			var first = device.BeginCommandList( QueueType.Graphics, "Binds the table" );
			first.Barrier( TextureBarrier.Transition( target, ImageLayout.Undefined, ImageLayout.General, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
			first.SetPipeline( pipeline );
			first.PushConstants( constants );
			first.Dispatch( 1, 1 );
			var pending = device.Submit( first );

			// Registered while it's in flight
			Register( "While pending" );

			// And while a list that bound the table records, between two of its dispatches
			var second = device.BeginCommandList( QueueType.Graphics, "Registers mid-list" );
			second.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite );
			second.SetPipeline( pipeline );
			second.PushConstants( constants );
			second.Dispatch( 1, 1 );
			Register( "While recording" );
			second.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite );
			second.Dispatch( 1, 1 );
			device.Wait( device.Submit( second ) );
			device.Wait( pending );
			device.WaitIdle();

			foreach ( var buffer in buffers ) device.Destroy( buffer );
			device.Destroy( target );
		}

		device.Dispose();

		string[] errors;
		lock ( messages ) errors = messages.Where( m => m.Severity == MessageSeverity.Error ).Select( m => $"{m.Id}: {m.Text}" ).ToArray();
		Assert.AreEqual( 0, errors.Length, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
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

	static byte[] LoadShader( string name )
	{
		using var stream = typeof( BorealisGpuSample.SampleScene ).Assembly.GetManifestResourceStream( name );
		var bytes = new byte[stream.Length];
		stream.ReadExactly( bytes );
		return bytes;
	}
}
