namespace Borealis.Gpu;

/// <summary>
/// A real GPU fault on purpose, for checking what a lost device's crash report holds on real hardware: a compute dispatch
/// that writes through a GPU address nothing is mapped at, which the driver reports as a page fault (VK_EXT_device_fault's
/// WRITE_INVALID) and loses the device for. Never used unless asked for (<c>-borealisgpu-forcefault</c>, a test's opt-in).
/// </summary>
public sealed unsafe partial class Device
{
	/// <summary>
	/// The compute shader, compiled with the repo's DXC (<c>dxc -spirv -fspv-target-env=vulkan1.3 -O3 -HV 2021 -T cs_6_6
	/// -E MainCs</c>) from:
	/// <code>
	/// // Writes through a GPU address that maps nothing: a page fault the driver reports (VK_EXT_device_fault), for checking
	/// // what a real device loss's crash report holds. Never run outside that check.
	/// struct Constants
	/// {
	/// 	uint64_t Address;
	/// };
	///
	/// [[vk::push_constant]] Constants g_Constants;
	///
	/// [numthreads( 64, 1, 1 )]
	/// void MainCs( uint3 id : SV_DispatchThreadID )
	/// {
	/// 	vk::RawBufferStore&lt;uint&gt;( g_Constants.Address + id.x * 4, 0xDEAD0000u + id.x );
	/// }
	/// </code>
	/// </summary>
	static readonly string FaultShader =
		"AwIjBwAGAQAAAA4AIgAAAAAAAAARAAIAAQAAABEAAgALAAAAEQACAOMUAAAOAAMA5BQAAAEAAAAPAAcABQAAAAEAAABNYWluQ3MAAAIAAAADAAAA"
		+ "EAAGAAEAAAARAAAAQAAAAAEAAAABAAAAAwADAAUAAACUAgAABQAJAAQAAAB0eXBlLlB1c2hDb25zdGFudC5Db25zdGFudHMABgAFAAQAAAAAAAAA"
		+ "QWRkcmVzcwAFAAUAAwAAAGdfQ29uc3RhbnRzAAUABAABAAAATWFpbkNzAABHAAQAAgAAAAsAAAAcAAAASAAFAAQAAAAAAAAAIwAAAAAAAABHAAMA"
		+ "BAAAAAIAAAAVAAQABQAAACAAAAABAAAAKwAEAAUAAAAGAAAAAAAAABUABAAHAAAAQAAAAAAAAAArAAUABwAAAAgAAAAAAAEAAAAAACsABQAHAAAA"
		+ "CQAAAAQAAAAAAAAAFQAEAAoAAAAgAAAAAAAAACsABAAKAAAACwAAAAAArd4eAAMABAAAAAcAAAAgAAQADAAAAAkAAAAEAAAAFwAEAA0AAAAKAAAA"
		+ "AwAAACAABAAOAAAAAQAAAA0AAAATAAIADwAAACEAAwAQAAAADwAAACAABAARAAAACQAAAAcAAAAgAAQAEgAAAOUUAAAKAAAAOwAEAAwAAAADAAAA"
		+ "CQAAADsABAAOAAAAAgAAAAEAAAAgAAQAEwAAAAEAAAAKAAAANgAFAA8AAAABAAAAAAAAABAAAAD4AAIAFAAAAEEABQARAAAAFQAAAAMAAAAGAAAA"
		+ "PQAEAAcAAAAWAAAAFQAAAEEABQATAAAAFwAAAAIAAAAGAAAAPQAEAAoAAAAYAAAAFwAAAHEABAAHAAAAGQAAABgAAACEAAUABwAAABoAAAAZAAAA"
		+ "CAAAAIAABQAHAAAAGwAAABYAAAAaAAAAfAAEABIAAAAcAAAAGwAAAD0ABgAKAAAAHQAAABwAAAACAAAABAAAAIAABQAHAAAAHgAAABsAAAAJAAAA"
		+ "gAAFAAoAAAAfAAAAHQAAAAsAAACAAAUACgAAACAAAAAfAAAAGAAAAHwABAASAAAAIQAAAB4AAAA+AAUAIQAAACAAAAACAAAABAAAAP0AAQA4AAEA";

	/// <summary>
	/// Lose the device on purpose with a page fault at <paramref name="address"/> (unmapped by default), on the graphics
	/// queue: the submission returns, and the next wait or submission sees the loss. Needs buffer device addresses
	/// (<see cref="DeviceOptions.BufferAddresses"/>). Returns what was submitted.
	/// </summary>
	public SyncPoint ForceGpuFault( ulong address = 0 )
	{
		if ( !bufferAddresses ) throw new InvalidOperationException( "A forced GPU fault writes through a buffer device address: make the device with BufferAddresses (-borealisgpu-bufferaddresses)" );
		var shader = CreateShader( Convert.FromBase64String( FaultShader ), "borealis_gpu_forced_fault.cs" );
		var pipeline = CreateComputePipeline( new ComputePipelineInfo { Shader = shader, Entry = "MainCs", Name = "borealis_gpu_forced_fault.cs" } );
		var list = BeginCommandList( QueueType.Graphics, "Forced GPU fault" );
		list.SetPipeline( pipeline );
		if ( address == 0 && ulong.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_GPU_FAULT_ADDRESS" ), System.Globalization.NumberStyles.HexNumber, null, out var asked ) ) address = asked;
		list.PushConstants( address == 0 ? 0x1000ul : address );
		list.Marker( "Faulting dispatch" );
		list.Dispatch( 1, 1 );
		return Submit( list );
	}
}
