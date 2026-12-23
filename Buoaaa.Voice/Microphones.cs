using System.Runtime.InteropServices;
using Buoaaa.Core;
using NAudio.Wave;

namespace Buoaaa.Voice;

/// <summary>The default microphone as Windows provides it.</summary>
public sealed class PlainMicrophone : IMicrophone
{
    WaveInEvent wave;

    public void Start(Action<byte[]> onFrame)
    {
        wave = new WaveInEvent { WaveFormat = new WaveFormat(Pcm.Rate, 16, 1), BufferMilliseconds = Pcm.FrameMs, NumberOfBuffers = 5 };
        wave.DataAvailable += (_, e) => { if (e.BytesRecorded > 0) onFrame(e.Buffer[..e.BytesRecorded]); };
        try { wave.StartRecording(); }
        catch (NAudio.MmException)
        {
            wave.Dispose(); wave = null;
            throw new AssistantException("I can't use the microphone. Check that one is connected and that Windows Settings › Privacy › Microphone allows desktop apps.");
        }
    }

    public void Stop() { var w = Interlocked.Exchange(ref wave, null); if (w == null) return; w.StopRecording(); w.Dispose(); }
    public void Dispose() => Stop();
}

/// <summary>
/// The microphone with the PC's own sound taken out, through Windows' Voice Capture component. With it you can
/// talk over the assistant without headphones. It needs something to be playing, so start the speaker first.
/// </summary>
public sealed class EchoFreeMicrophone(bool strong = true) : IMicrophone
{
    [ComImport, Guid("d8ad0f58-5494-4102-97c5-ec798e59bcf4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMediaObject
    {
        [PreserveSig] int GetStreamCount(out int i, out int o);
        [PreserveSig] int GetInputStreamInfo(int i, out int f);
        [PreserveSig] int GetOutputStreamInfo(int i, out int f);
        [PreserveSig] int GetInputType(int i, int n, IntPtr t);
        [PreserveSig] int GetOutputType(int i, int n, IntPtr t);
        [PreserveSig] int SetInputType(int i, IntPtr t, int f);
        [PreserveSig] int SetOutputType(int i, ref MediaType t, int f);
        [PreserveSig] int GetInputCurrentType(int i, IntPtr t);
        [PreserveSig] int GetOutputCurrentType(int i, IntPtr t);
        [PreserveSig] int GetInputSizeInfo(int i, out int a, out int b, out int c);
        [PreserveSig] int GetOutputSizeInfo(int i, out int a, out int b);
        [PreserveSig] int GetInputMaxLatency(int i, out long t);
        [PreserveSig] int SetInputMaxLatency(int i, long t);
        [PreserveSig] int Flush();
        [PreserveSig] int Discontinuity(int i);
        [PreserveSig] int AllocateStreamingResources();
        [PreserveSig] int FreeStreamingResources();
        [PreserveSig] int GetInputStatus(int i, out int f);
        [PreserveSig] int ProcessInput(int i, IntPtr b, int f, long a, long c);
        [PreserveSig] int ProcessOutput(int f, int count, ref OutputBuffer b, out int status);
        [PreserveSig] int Lock(int l);
    }
    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int n);
        [PreserveSig] int GetAt(int i, out PropertyKey k);
        [PreserveSig] int GetValue(ref PropertyKey k, out PropVariant v);
        [PreserveSig] int SetValue(ref PropertyKey k, ref PropVariant v);
        [PreserveSig] int Commit();
    }
    [ComImport, Guid("59eff8b9-938c-4a26-82f2-95cb84cdc837"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMediaBuffer
    {
        [PreserveSig] int SetLength(int n);
        [PreserveSig] int GetMaxLength(out int n);
        [PreserveSig] int GetBufferAndLength(IntPtr data, IntPtr length);
    }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Id; public int Pid; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public short Type; [FieldOffset(8)] public int Int; [FieldOffset(8)] public short Bool; }
    [StructLayout(LayoutKind.Sequential)]
    struct MediaType { public Guid Major, Sub; public int Fixed, Temporal, SampleSize; public Guid Format; public IntPtr Unknown; public int FormatSize; public IntPtr FormatData; }
    [StructLayout(LayoutKind.Sequential)] struct OutputBuffer { public IntPtr Buffer; public int Status; public long Time, Length; }
    [StructLayout(LayoutKind.Sequential, Pack = 2)] struct WaveFormatEx { public short Tag, Channels; public int Rate, Bytes; public short Align, Bits, Size; }

    sealed class Memory : IMediaBuffer, IDisposable
    {
        public readonly int Max; public readonly IntPtr Data; public int Used;
        public Memory(int size) { Max = size; Data = Marshal.AllocHGlobal(size); }
        public int SetLength(int n) { Used = n; return 0; }
        public int GetMaxLength(out int n) { n = Max; return 0; }
        public int GetBufferAndLength(IntPtr data, IntPtr length)
        {
            if (data != IntPtr.Zero) Marshal.WriteIntPtr(data, Data);
            if (length != IntPtr.Zero) Marshal.WriteInt32(length, Used);
            return 0;
        }
        public void Dispose() => Marshal.FreeHGlobal(Data);
    }

    static readonly Guid aec = new("745057c7-f353-4f2d-a7ee-58434477730e"), keys = new("6f52c567-0360-4bd2-9617-ccbf1421c939");
    const int NothingPlaying = unchecked((int)0x87CC000A);
    Thread thread; volatile bool run;

    public void Start(Action<byte[]> onFrame)
    {
        var started = new TaskCompletionSource(); run = true;
        thread = new Thread(() => Work(onFrame, started)) { IsBackground = true, Name = "Echo-free microphone", Priority = ThreadPriority.AboveNormal };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        started.Task.GetAwaiter().GetResult();
    }

    static void Check(int hr, string step) { if (hr < 0) throw new AssistantException("Echo removal isn't available (" + step + ", 0x" + hr.ToString("X8") + ")."); }

    void Work(Action<byte[]> onFrame, TaskCompletionSource started)
    {
        object source = null; Memory memory = null; IntPtr pointer = IntPtr.Zero, format = IntPtr.Zero;
        try
        {
            source = Activator.CreateInstance(Type.GetTypeFromCLSID(aec));
            var media = (IMediaObject)source; var store = (IPropertyStore)source;
            void Set(int pid, PropVariant v) { var k = new PropertyKey { Id = keys, Pid = pid }; Check(store.SetValue(ref k, ref v), "setting " + pid); }
            Set(2, new PropVariant { Type = 3, Int = 0 });    // one microphone, with echo removal
            Set(3, new PropVariant { Type = 11, Bool = -1 }); // the component opens the devices itself
            if (strong)
            {
                Set(5, new PropVariant { Type = 11, Bool = -1 }); // allows the choices below
                Set(7, new PropVariant { Type = 3, Int = 256 });  // milliseconds of room echo to follow
                Set(8, new PropVariant { Type = 3, Int = 1 });    // take out steady noise, such as a fan
                Set(10, new PropVariant { Type = 3, Int = 2 });   // press down whatever echo is left, twice
            }

            format = Marshal.AllocCoTaskMem(18);
            Marshal.StructureToPtr(new WaveFormatEx { Tag = 1, Channels = 1, Rate = Pcm.Rate, Bytes = Pcm.Rate * 2, Align = 2, Bits = 16 }, format, false);
            var type = new MediaType {
                Major = new("73647561-0000-0010-8000-00aa00389b71"), Sub = new("00000001-0000-0010-8000-00aa00389b71"), Fixed = 1, SampleSize = 2,
                Format = new("05589f81-c356-11ce-bf01-00aa0055595a"), FormatSize = 18, FormatData = format };
            Check(media.SetOutputType(0, ref type, 0), "format");
            Check(media.AllocateStreamingResources(), "devices");

            memory = new Memory(Pcm.Rate * 2);
            pointer = Marshal.GetComInterfaceForObject<Memory, IMediaBuffer>(memory);
            var frame = new byte[Pcm.FrameBytes]; int have = 0; long lastSound = Environment.TickCount64;
            while (run)
            {
                bool more;
                do
                {
                    memory.Used = 0;
                    var buffer = new OutputBuffer { Buffer = pointer };
                    int hr = media.ProcessOutput(0, 1, ref buffer, out _);
                    if (hr == NothingPlaying) hr = 1; else Check(hr, "sound");
                    more = (buffer.Status & 0x01000000) != 0;
                    if (hr == 0 && memory.Used > 0)
                    {
                        lastSound = Environment.TickCount64; started.TrySetResult();
                        for (int at = 0; at < memory.Used;)
                        {
                            int n = Math.Min(frame.Length - have, memory.Used - at);
                            Marshal.Copy(memory.Data + at, frame, have, n);
                            at += n; have += n;
                            if (have == frame.Length) { onFrame(frame); frame = new byte[Pcm.FrameBytes]; have = 0; }
                        }
                    }
                } while (more && run);
                if (Environment.TickCount64 - lastSound > 1500) throw new AssistantException("The microphone stopped sending sound.");
                Thread.Sleep(10);
            }
            media.FreeStreamingResources();
        }
        catch (Exception e)
        {
            if (!started.TrySetException(e)) { Failed?.Invoke(e); }
        }
        finally
        {
            started.TrySetResult();
            if (pointer != IntPtr.Zero) Marshal.Release(pointer);
            if (source != null) Marshal.FinalReleaseComObject(source);
            memory?.Dispose();
            if (format != IntPtr.Zero) Marshal.FreeCoTaskMem(format);
        }
    }

    /// <summary>Raised when the microphone stops by itself after a good start.</summary>
    public event Action<Exception> Failed;

    public void Stop() { run = false; var t = Interlocked.Exchange(ref thread, null); if (t != null && t != Thread.CurrentThread) t.Join(1500); }
    public void Dispose() => Stop();
}

/// <summary>Records one request and stops by itself when you stop talking.</summary>
public sealed class Recorder
{
    volatile bool finish, heard;
    public bool HasSpeech => heard;
    public void Finish() => finish = true;

    /// <summary>Blocks until speech ends. Returns a WAV file, or null when nothing was said.</summary>
    public byte[] Record(Action<double> onLevel, CancellationToken ct, int waitMs = 7000)
    {
        var frames = new System.Collections.Concurrent.BlockingCollection<byte[]>();
        using var mic = new PlainMicrophone();
        var gate = new SpeechGate(Pcm.FrameMs, waitMs); var pcm = new MemoryStream();
        mic.Start(frames.Add);
        while (!finish)
        {
            if (!frames.TryTake(out var f, 3000, ct)) throw new AssistantException("The microphone stopped sending sound.");
            pcm.Write(f);
            double level = Pcm.Level(f);
            onLevel(Math.Min(1, level * 9));
            bool over = gate.Feed(level); heard = gate.Heard;
            if (over) break;
        }
        return gate.Heard ? Pcm.ToWav(pcm.ToArray()) : null;
    }
}
