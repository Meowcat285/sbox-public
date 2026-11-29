using Borealis.Backend;
using Borealis.Gpu;

namespace BorealisGpuTests;

/// <summary>
/// Material constants a dropped material object held (<c>MaterialObjectCache</c>'s retired ranges) go back to be written
/// again only once the GPU has finished the frame they were retired in: with four frames in flight and the GPU held back,
/// the frames after don't get the range, and what the GPU reads there is still what was written for it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MaterialConstantRetireTests
{
	/// <summary>A device with four frames in flight and validation, its messages into <paramref name="messages"/>.</summary>
	static Device FourFramesInFlight( List<DeviceMessage> messages )
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		try
		{
			return Device.Create( new DeviceOptions
			{
				ApplicationName = "Borealis.Gpu.Test",
				Validation = true,
				Presentation = false,
				FramesInFlight = 4,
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

	[TestMethod]
	[Timeout( 60_000 )]
	public unsafe void RetiredConstantsWaitForTheGpuToFinishTheirFrame()
	{
		var messages = new List<DeviceMessage>();
		using ( var device = FourFramesInFlight( messages ) )
		{
			Assert.AreEqual( 4, device.FramesInFlight );
			var compute = device.QueueFor( QueueType.Compute );
			if ( compute == device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue to hold the GPU back with" );

			using var backend = new BackendDevice( device );
			var cache = backend.MaterialCache;
			const int size = 256;

			device.BeginFrame();
			cache.NextEpoch();
			var offset = cache.AllocateMaterialConstants( size, out var data );
			data.Fill( 0xAA );
			var constants = cache.MaterialConstants( 0, offset, size );
			var readback = device.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "What the held-back list read" } );

			// The consumer: a list of this frame that reads the constants, held back on a compute value only the host signals
			ulong held;
			lock ( compute.SubmitLock )
			{
				held = compute.Next();
				System.Threading.Volatile.Write( ref compute.Flushed, held );
			}

			var list = device.BeginCommandList( QueueType.Graphics, "Held-back reader" );
			list.CopyBuffer( constants.Buffer, constants.Offset, readback, 0, size );
			list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
			var read = device.Submit( list, [new SyncPoint( QueueType.Compute, held )] );

			// Its material object dropped in the same frame
			cache.Retire( new ConstantVariant( [offset], [size] ) );

			var info = new Borealis.Gpu.Vulkan.VkSemaphoreSignalInfo { sType = Borealis.Gpu.Vulkan.VkStructureType.SemaphoreSignalInfo, semaphore = compute.Timeline, value = held };
			long used;
			try
			{
				// The frames four in flight allow before the held-back one must finish: each sweeps and writes new constants
				for ( int frame = 1; frame < device.FramesInFlight; frame++ )
				{
					device.BeginFrame();
					cache.NextEpoch();
					var again = cache.AllocateMaterialConstants( size, out var fresh );
					fresh.Fill( (byte)frame );
					Assert.AreNotEqual( offset, again, $"{frame} frames on, with the GPU still to read the retired range, it was given out again" );
				}

				Assert.IsFalse( device.IsComplete( read ), "the reader is still held back" );
				used = cache.ConstantBytes;
			}
			finally
			{
				// The GPU gets there (also when the test failed, so the device can go)
				Assert.AreEqual( 0, (int)device.Vk.vkSignalSemaphore( device.Vk.Device, &info ) );
				device.Wait( read );
			}

			// It read what was written for it
			var bytes = device.Map( readback )[..size].ToArray();
			Assert.IsTrue( bytes.All( b => b == 0xAA ), $"the GPU read the constants written for it, not later frames': {string.Join( ",", bytes.Take( 8 ) )}" );

			// Then the range goes back, without anything waiting for it
			for ( int frame = 0; frame < device.FramesInFlight; frame++ )
			{
				device.BeginFrame();
				cache.NextEpoch();
			}

			Assert.AreEqual( used - size, cache.ConstantBytes, "freed once the GPU finished its frame" );
			device.Destroy( readback );
			device.WaitIdle();
		}

		lock ( messages )
		{
			var errors = messages.Where( m => m.Severity == MessageSeverity.Error ).Select( m => m.Text ).ToArray();
			Assert.AreEqual( 0, errors.Length, string.Join( "\n", errors ) );
		}
	}
}
