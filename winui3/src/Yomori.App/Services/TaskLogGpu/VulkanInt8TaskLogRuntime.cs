using System.ComponentModel;
using System.Runtime.InteropServices;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkDevice = Silk.NET.Vulkan.Device;

namespace Yomori.Services;

/// <summary>One dispatch for the released INT8 layout: 1152 IDs in, six logits out.</summary>
internal sealed unsafe class VulkanInt8TaskLogRuntime : ITaskLogGpuRuntime
{
    private const int WeightBytes = 1_061_540;
    private const int InputBytes = 3 * TaskLogInt8Features.Slots * sizeof(uint);
    private const int LogitBytes = 6 * sizeof(float);
    private readonly Vk _vk;
    private Instance _instance;
    private VkDevice _device;
    private Queue _queue;
    private PhysicalDeviceMemoryProperties _memory;
    private CommandPool _commands;
    private Fence _fence;
    private DescriptorSetLayout _descriptorLayout;
    private DescriptorPool _descriptorPool;
    private ShaderModule _shader;
    private PipelineLayout _layout;
    private Pipeline _pipeline;
    private CommandBuffer _dispatch;
    private GpuBuffer? _input, _weights, _output, _staging;
    private bool _submissionUncertain;
    private bool _disposed;
    public string Device { get; private set; } = "Vulkan";

    public VulkanInt8TaskLogRuntime(string directory)
    {
        var weights = File.ReadAllBytes(Path.Combine(directory, "classifier-int8.bin"));
        var spv = File.ReadAllBytes(Path.Combine(directory, "classifier.spv"));
        if (weights.Length != WeightBytes || spv.Length < 20 || spv.Length % 4 != 0 ||
            System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spv) != 0x07230203)
            throw new InvalidDataException("Unexpected Vulkan INT8 artifact layout.");
        if (!SetDefaultDllDirectories(0x800)) throw new Win32Exception(Marshal.GetLastWin32Error());
        _vk = Vk.GetApi();
        try
        {
            var app = new ApplicationInfo { SType = StructureType.ApplicationInfo, ApiVersion = Vk.Version10 };
            var instance = new InstanceCreateInfo { SType = StructureType.InstanceCreateInfo, PApplicationInfo = &app };
            Check(_vk.CreateInstance(&instance, null, out _instance));
            _vk.CurrentInstance = _instance;
            var (physical, family, adapter) = SelectAdapter();
            Device = adapter;
            _vk.GetPhysicalDeviceMemoryProperties(physical, out _memory);
            float priority = 1;
            var queue = new DeviceQueueCreateInfo { SType = StructureType.DeviceQueueCreateInfo,
                QueueFamilyIndex = family, QueueCount = 1, PQueuePriorities = &priority };
            var device = new DeviceCreateInfo { SType = StructureType.DeviceCreateInfo,
                QueueCreateInfoCount = 1, PQueueCreateInfos = &queue };
            Check(_vk.CreateDevice(physical, &device, null, out _device));
            _vk.CurrentDevice = _device;
            _vk.GetDeviceQueue(_device, family, 0, out _queue);
            var commandPool = new CommandPoolCreateInfo { SType = StructureType.CommandPoolCreateInfo, QueueFamilyIndex = family };
            Check(_vk.CreateCommandPool(_device, &commandPool, null, out _commands));
            var fence = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
            Check(_vk.CreateFence(_device, &fence, null, out _fence));

            const BufferUsageFlags storage = BufferUsageFlags.StorageBufferBit;
            const MemoryPropertyFlags host = MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit;
            _input = CreateBuffer(InputBytes, storage, host, map: true);
            _output = CreateBuffer(LogitBytes, storage, host, map: true);
            _weights = CreateBuffer(WeightBytes, storage | BufferUsageFlags.TransferDstBit, MemoryPropertyFlags.DeviceLocalBit);
            _staging = CreateBuffer(WeightBytes, BufferUsageFlags.TransferSrcBit, host, map: true);
            weights.AsSpan().CopyTo(new Span<byte>(_staging.Map, WeightBytes));
            var upload = BeginCommand(CommandBufferUsageFlags.OneTimeSubmitBit);
            var copy = new BufferCopy { Size = WeightBytes };
            _vk.CmdCopyBuffer(upload, _staging.Buffer, _weights.Buffer, 1, &copy);
            Barrier(upload, PipelineStageFlags.TransferBit, AccessFlags.TransferWriteBit,
                PipelineStageFlags.ComputeShaderBit, AccessFlags.ShaderReadBit);
            Check(_vk.EndCommandBuffer(upload));
            Submit(upload);
            _vk.FreeCommandBuffers(_device, _commands, 1, &upload);
            _staging.Dispose();
            _staging = null;

            var descriptors = CreateDescriptors(_input, _weights, _output);
            fixed (byte* shaderCode = spv)
            {
                var shader = new ShaderModuleCreateInfo { SType = StructureType.ShaderModuleCreateInfo,
                    CodeSize = (nuint)spv.Length, PCode = (uint*)shaderCode };
                Check(_vk.CreateShaderModule(_device, &shader, null, out _shader));
            }
            var setLayout = _descriptorLayout;
            var layout = new PipelineLayoutCreateInfo { SType = StructureType.PipelineLayoutCreateInfo,
                SetLayoutCount = 1, PSetLayouts = &setLayout };
            Check(_vk.CreatePipelineLayout(_device, &layout, null, out _layout));
            fixed (byte* entry = "main\0"u8)
            {
                var stage = new PipelineShaderStageCreateInfo { SType = StructureType.PipelineShaderStageCreateInfo,
                    Stage = ShaderStageFlags.ComputeBit, Module = _shader, PName = entry };
                var pipeline = new ComputePipelineCreateInfo { SType = StructureType.ComputePipelineCreateInfo,
                    Stage = stage, Layout = _layout, BasePipelineIndex = -1 };
                Check(_vk.CreateComputePipelines(_device, default, 1, &pipeline, null, out _pipeline));
            }
            _dispatch = BeginCommand();
            _vk.CmdBindPipeline(_dispatch, PipelineBindPoint.Compute, _pipeline);
            _vk.CmdBindDescriptorSets(_dispatch, PipelineBindPoint.Compute, _layout, 0, 1, &descriptors, 0, null);
            _vk.CmdDispatch(_dispatch, 1, 1, 1);
            Barrier(_dispatch, PipelineStageFlags.ComputeShaderBit, AccessFlags.ShaderWriteBit,
                PipelineStageFlags.HostBit, AccessFlags.HostReadBit);
            Check(_vk.EndCommandBuffer(_dispatch));
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.vulkan-int8-task-log-r.vulkan-int8-task-lo.0d01ea7b", handledRoute: true);
            Dispose(); throw;
        }
    }

    private (PhysicalDevice Adapter, uint Family, string Name) SelectAdapter()
    {
        uint count = 0;
        Check(_vk.EnumeratePhysicalDevices(_instance, &count, null));
        if (count is 0 or > 128) throw new InvalidOperationException("No usable Vulkan adapters.");
        var devices = new PhysicalDevice[(int)count];
        fixed (PhysicalDevice* ptr = devices) Check(_vk.EnumeratePhysicalDevices(_instance, &count, ptr));
        foreach (var type in new[] { PhysicalDeviceType.DiscreteGpu, PhysicalDeviceType.IntegratedGpu })
            foreach (var hardware in devices.Take((int)count))
            {
                _vk.GetPhysicalDeviceProperties(hardware, out var properties);
                if (properties.DeviceType != type || properties.Limits.MaxComputeWorkGroupInvocations < 64 ||
                    properties.Limits.MaxComputeWorkGroupSize[0] < 64 || properties.Limits.MaxStorageBufferRange < WeightBytes) continue;
                var name = Marshal.PtrToStringUTF8((nint)properties.DeviceName) ?? "Vulkan GPU";
                uint familyCount = 0;
                _vk.GetPhysicalDeviceQueueFamilyProperties(hardware, &familyCount, null);
                if (familyCount is 0 or > 128) continue;
                var families = new QueueFamilyProperties[(int)familyCount];
                fixed (QueueFamilyProperties* ptr = families) _vk.GetPhysicalDeviceQueueFamilyProperties(hardware, &familyCount, ptr);
                for (uint i = 0; i < familyCount; i++)
                    if (families[i].QueueCount > 0 && (families[i].QueueFlags & QueueFlags.ComputeBit) != 0)
                        return (hardware, i, name);
            }
        throw new InvalidOperationException("No hardware Vulkan compute queue is available.");
    }

    private DescriptorSet CreateDescriptors(GpuBuffer input, GpuBuffer weights, GpuBuffer output)
    {
        var bindings = stackalloc DescriptorSetLayoutBinding[3];
        for (uint i = 0; i < 3; i++) bindings[i] = new DescriptorSetLayoutBinding { Binding = i,
            DescriptorType = DescriptorType.StorageBuffer, DescriptorCount = 1, StageFlags = ShaderStageFlags.ComputeBit };
        var descLayout = new DescriptorSetLayoutCreateInfo { SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 3, PBindings = bindings };
        Check(_vk.CreateDescriptorSetLayout(_device, &descLayout, null, out _descriptorLayout));
        var size = new DescriptorPoolSize { Type = DescriptorType.StorageBuffer, DescriptorCount = 3 };
        var pool = new DescriptorPoolCreateInfo { SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1, PoolSizeCount = 1, PPoolSizes = &size };
        Check(_vk.CreateDescriptorPool(_device, &pool, null, out _descriptorPool));
        var layout = _descriptorLayout;
        var alloc = new DescriptorSetAllocateInfo { SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = _descriptorPool, DescriptorSetCount = 1, PSetLayouts = &layout };
        DescriptorSet set;
        Check(_vk.AllocateDescriptorSets(_device, &alloc, &set));
        var infos = stackalloc DescriptorBufferInfo[3];
        var writes = stackalloc WriteDescriptorSet[3];
        var buffers = new[] { input, weights, output };
        for (uint i = 0; i < 3; i++)
        {
            infos[i] = new DescriptorBufferInfo { Buffer = buffers[i].Buffer, Range = buffers[i].Size };
            writes[i] = new WriteDescriptorSet { SType = StructureType.WriteDescriptorSet,
                DstSet = set, DstBinding = i, DescriptorCount = 1, DescriptorType = DescriptorType.StorageBuffer, PBufferInfo = &infos[i] };
        }
        _vk.UpdateDescriptorSets(_device, 3, writes, 0, null);
        return set;
    }

    private CommandBuffer BeginCommand(CommandBufferUsageFlags flags = 0)
    {
        var alloc = new CommandBufferAllocateInfo { SType = StructureType.CommandBufferAllocateInfo, CommandPool = _commands,
            Level = CommandBufferLevel.Primary, CommandBufferCount = 1 };
        CommandBuffer command;
        Check(_vk.AllocateCommandBuffers(_device, &alloc, &command));
        var begin = new CommandBufferBeginInfo { SType = StructureType.CommandBufferBeginInfo, Flags = flags };
        Check(_vk.BeginCommandBuffer(command, &begin));
        return command;
    }

    private void Barrier(CommandBuffer cmd, PipelineStageFlags source, AccessFlags available, PipelineStageFlags dest, AccessFlags visible)
    {
        var dependency = new MemoryBarrier { SType = StructureType.MemoryBarrier, SrcAccessMask = available, DstAccessMask = visible };
        _vk.CmdPipelineBarrier(cmd, source, dest, 0, 1, &dependency, 0, null, 0, null);
    }

    private void Submit(CommandBuffer command)
    {
        var submit = new SubmitInfo { SType = StructureType.SubmitInfo, CommandBufferCount = 1, PCommandBuffers = &command };
        var fence = _fence;
        _submissionUncertain = true;
        Check(_vk.QueueSubmit(_queue, 1, &submit, fence), "log-model.vulkan-queue-submit");
        Check(_vk.WaitForFences(_device, 1, &fence, true, 5_000_000_000), "log-model.vulkan-wait-fence");
        _submissionUncertain = false;
        Check(_vk.ResetFences(_device, 1, &fence), "log-model.vulkan-reset-fence");
    }

    private GpuBuffer CreateBuffer(ulong bytes, BufferUsageFlags flags, MemoryPropertyFlags type, bool map = false)
    {
        var result = new GpuBuffer(_vk, _device, bytes);
        try
        {
            var create = new BufferCreateInfo { SType = StructureType.BufferCreateInfo, Size = bytes, Usage = flags,
                SharingMode = SharingMode.Exclusive };
            Check(_vk.CreateBuffer(_device, &create, null, out result.Buffer));
            _vk.GetBufferMemoryRequirements(_device, result.Buffer, out var required);
            var index = -1;
            for (var i = 0; i < _memory.MemoryTypeCount; i++)
                if ((required.MemoryTypeBits & (1u << i)) != 0 && (_memory.MemoryTypes[i].PropertyFlags & type) == type)
                { index = i; break; }
            if (index < 0) throw new InvalidOperationException("Required Vulkan memory type is unavailable.");
            var alloc = new MemoryAllocateInfo { SType = StructureType.MemoryAllocateInfo,
                AllocationSize = required.Size, MemoryTypeIndex = (uint)index };
            Check(_vk.AllocateMemory(_device, &alloc, null, out result.Memory));
            Check(_vk.BindBufferMemory(_device, result.Buffer, result.Memory, 0));
            if (map)
            {
                void* address;
                Check(_vk.MapMemory(_device, result.Memory, 0, bytes, 0, &address));
                result.Map = address;
            }
            return result;
        }
        catch {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.forwarded.vulkan-int8-task-log-r.create-buffer.4b50e6a6", handledRoute: true);
            result.Dispose(); throw;
        }
    }

    public TaskLogModelJudgment Evaluate(TaskLogModelInput input) =>
        TaskLogModelJudgment.FromLabel(TaskLogModelWire.SelectLabel(EvaluateLogits(input)));

    internal float[] EvaluateLogits(TaskLogModelInput input) => ScorePacked(TaskLogInt8Features.Encode(input));

    internal float[] ScorePacked(ReadOnlySpan<uint> ids)
    {
        if (ids.Length != 3 * TaskLogInt8Features.Slots) throw new InvalidDataException("Unexpected INT8 feature count.");
        ids.CopyTo(new Span<uint>(_input!.Map, ids.Length));
        Submit(_dispatch);
        return new ReadOnlySpan<float>(_output!.Map, 6).ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // On timeout or device loss do not free in-use GPU resources or wait indefinitely;
        // the isolated worker exits and the OS/driver reclaims the device.
        if (_submissionUncertain) return;
        if (_device.Handle != 0)
        {
            if (_fence.Handle != 0) _vk.DestroyFence(_device, _fence, null);
            if (_commands.Handle != 0) _vk.DestroyCommandPool(_device, _commands, null);
            if (_pipeline.Handle != 0) _vk.DestroyPipeline(_device, _pipeline, null);
            if (_layout.Handle != 0) _vk.DestroyPipelineLayout(_device, _layout, null);
            if (_shader.Handle != 0) _vk.DestroyShaderModule(_device, _shader, null);
            if (_descriptorPool.Handle != 0) _vk.DestroyDescriptorPool(_device, _descriptorPool, null);
            if (_descriptorLayout.Handle != 0) _vk.DestroyDescriptorSetLayout(_device, _descriptorLayout, null);
            _staging?.Dispose(); _output?.Dispose(); _weights?.Dispose(); _input?.Dispose();
            _vk.DestroyDevice(_device, null);
        }
        if (_instance.Handle != 0) _vk.DestroyInstance(_instance, null);
        _vk.Dispose();
    }

    private static void Check(Result result, string operation = "log-model.vulkan-result")
    {
        if (result != Result.Success)
            throw new TaskLogGpuException(operation, (int)result, $"Vulkan compute failed: {result}.");
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDefaultDllDirectories(uint flags);

    private sealed class GpuBuffer(Vk vk, VkDevice device, ulong size) : IDisposable
    {
        public readonly ulong Size = size;
        public VkBuffer Buffer;
        public DeviceMemory Memory;
        public void* Map;
        public void Dispose()
        {
            if (Map != null) vk.UnmapMemory(device, Memory);
            if (Buffer.Handle != 0) vk.DestroyBuffer(device, Buffer, null);
            if (Memory.Handle != 0) vk.FreeMemory(device, Memory, null);
        }
    }
}
