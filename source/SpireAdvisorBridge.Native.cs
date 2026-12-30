using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace SpireAutopilot;

internal sealed partial class SpireAdvisorBridge
{
    private static string nativeRoot = "";
    private static volatile Func<JsonObject, byte[], JsonObject>? localExchange;
    private static volatile string nativeStatus = "进入对局后自动加载本机模型";
    private static volatile bool loadingModel;
    internal static bool NativeBusy => loadingModel && compatibilityIssue == null;

    private static void InstallNative(Assembly advisor)
    {
        // Mobile launchers can load the main assembly from bytes. The game's
        // registered mod directory remains available in that case.
        var mod = ModManager.Mods.FirstOrDefault(m => m.manifest?.id == "SpireAutopilot" &&
            m.state is ModLoadState.None or ModLoadState.Loaded);
        string location = typeof(SpireAdvisorBridge).Assembly.Location;
        foreach (string? candidate in new[] { mod?.path, Path.GetDirectoryName(location),
            Path.Combine(OS.GetUserDataDir(), "mods", "SpireAutopilot") })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            string path = candidate.StartsWith("user://") || candidate.StartsWith("res://")
                ? ProjectSettings.GlobalizePath(candidate) : candidate;
            string root = Path.GetFullPath(Path.Combine(path, "advisor", "onnx"));
            if (!File.Exists(Path.Combine(root, "SpireAutopilot.Native.dll"))) continue;
            nativeRoot = root;
            break;
        }
        if (nativeRoot.Length == 0) throw new DirectoryNotFoundException("缺少 advisor/onnx，请重新导入安卓完整版");
        var client = RequireType(advisor, "SpireAdvisor.Net.AdvisorClient");
        Patcher.Patch(Method(client, "Run"), transpiler: Hook(nameof(UseInProcessWorker)));
    }

    // Keep all managed ORT dependencies in the same isolated ALC. A separate
    // ONNX mod must not take ownership of this package's P/Invoke resolver.
    private sealed class NativeContext(string root) : AssemblyLoadContext("SpireAutopilot.Android.ONNX")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is "OnnxLib" or "Microsoft.ML.OnnxRuntime" or "System.Numerics.Tensors")
                return LoadFromAssemblyPath(Path.Combine(root, name.Name + ".dll"));
            // Godot can supply its own System.Text.Json. The request and reply
            // types must have the same identity on both sides of the delegate.
            if (name.Name == "System.Text.Json") return typeof(JsonObject).Assembly;
            return GetLoadContext(typeof(SpireAdvisorBridge).Assembly)!.Assemblies
                .FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(a.GetName(), name));
        }

        internal IDisposable Open(Assembly advisor, out Func<JsonObject, byte[], JsonObject> exchange)
        {
            var runtime = LoadFromAssemblyName(new AssemblyName("Microsoft.ML.OnnxRuntime"));
            var lib = LoadFromAssemblyName(new AssemblyName("OnnxLib"));
            var native = new Lazy<nint>(() =>
            {
                if (OperatingSystem.IsWindows())
                    return NativeLibrary.Load(Path.Combine(root, "onnxruntime.dll"));
                if (RuntimeInformation.ProcessArchitecture != Architecture.Arm64)
                    throw new PlatformNotSupportedException("请使用 ARM64 安卓启动器");
                string so = Path.Combine(root, "runtimes", "android-arm64", "native", "libonnxruntime.so");
                if (!File.Exists(so)) throw new FileNotFoundException("缺少安卓 ARM64 推理库", so);
                // Some Android launchers report Linux. Invoke the packaged loader
                // explicitly so both hosts use exactly the same ARM64 library.
                var load = Method(RequireType(lib, "OnnxLib.Mod"), "LoadAndroidNative")
                    .CreateDelegate<Func<string, nint>>();
                nint handle = load(so);
                return handle != 0 ? handle : throw new DllNotFoundException("安卓推理库加载失败");
            });
            NativeLibrary.SetDllImportResolver(runtime, (name, _, _) =>
                name == "onnxruntime" ? native.Value : IntPtr.Zero);
            var probe = Method(RequireType(lib, "OnnxLib.Onnx"), "Probe").Invoke(null, null)!;
            GD.Print("[SpireAutopilot] In-process ONNX Runtime " + Property(probe.GetType(), "Version").GetValue(probe));
            var payload = LoadFromAssemblyPath(Path.Combine(root, "SpireAutopilot.Native.dll"));
            var type = RequireType(payload, "SpireAutopilot.Native.LocalPolicy");
            var hash = Method(RequireType(advisor, "SpireAdvisor.Advisor.FrameSource"), "ContentHash")
                .CreateDelegate<Func<byte[], ulong>>();
            Action<string> report = text => GD.Print("[SpireAutopilot] " + text);
            var policy = (IDisposable)Activator.CreateInstance(type, root, hash, report)!;
            exchange = Method(type, "Exchange").CreateDelegate<Func<JsonObject, byte[], JsonObject>>(policy);
            return policy;
        }
    }

    // Reuse the upstream worker, lock, latest-frame slot, control queue and serial
    // numbers. Nothing opens a socket, starts a service or handles game UI here.
    private static IEnumerable<CodeInstruction> UseInProcessWorker(IEnumerable<CodeInstruction> _)
    {
        // The TCP client's original body has exception filters unsupported by some
        // mobile emitters. Replace the entire body before generating the method.
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Call, Method(typeof(SpireAdvisorBridge), nameof(RunNative)));
        yield return new CodeInstruction(OpCodes.Ret);
    }

    private static void RunNative(object __instance)
    {
        var client = __instance.GetType();
        FieldInfo F(string name) => Field(client, name);
        object Get(string name) => F(name).GetValue(__instance)!;
        try
        {
            nativeStatus = "正在准备本机推理";
            var gate = Get("_lock");
            var wake = (AutoResetEvent)Get("_wake");
            var stop = ((CancellationTokenSource)Get("_disposeCts")).Token;
            var requests = Get("_controlQueue");
            var dequeue = Method(requests.GetType(), "TryDequeue");
            var controls = (Queue<(long, JsonObject)>)Get("_controlReplies");
            var pending = F("_pending");
            var serial = Field(pending.FieldType, "Serial");
            var header = Field(pending.FieldType, "Header");
            var frame = Field(pending.FieldType, "Frame");
            var context = new NativeContext(nativeRoot);
            using var policy = context.Open(client.Assembly, out var exchange);
            localExchange = exchange;
            var hello = exchange(new JsonObject { ["op"] = "hello" }, []);
            lock (gate)
            {
                F("_hello").SetValue(__instance, hello);
                F("_connectGeneration").SetValue(__instance, 1);
                Thread.MemoryBarrier();
                F("Connected").SetValue(__instance, true);
                nativeStatus = "本机推理已就绪，进入对局后自动加载角色";
            }
            while (!stop.IsCancellationRequested)
            {
                object? request;
                bool control;
                lock (gate)
                {
                    object?[] args = [null];
                    control = (bool)dequeue.Invoke(requests, args)!;
                    request = control ? args[0] : pending.GetValue(__instance);
                    if (!control) pending.SetValue(__instance, null);
                }
                if (request == null) { wake.WaitOne(500); continue; }
                long id = (long)serial.GetValue(request)!;
                JsonObject reply;
                try
                {
                    var h = (JsonObject)header.GetValue(request)!;
                    loadingModel = true;
                    reply = exchange(h, (byte[])frame.GetValue(request)!);
                    if (reply["model_character"]?.GetValue<string>() is { } role)
                        nativeStatus = "SpireAdvisor 本机推理已就绪 · " + role;
                }
                catch (Exception error)
                {
                    string reason = error.GetBaseException().Message;
                    GD.PushWarning("[SpireAutopilot] ONNX inference: " + reason);
                    nativeStatus = "本机推理异常，请检查角色权重或重新导入完整版";
                    reply = new JsonObject { ["ok"] = false, ["error"] = reason };
                }
                finally { loadingModel = false; }
                lock (gate)
                {
                    if (stop.IsCancellationRequested) break;
                    if (control) controls.Enqueue((id, reply));
                    else
                    {
                        F("_replySerial").SetValue(__instance, id);
                        F("_reply").SetValue(__instance, reply);
                    }
                }
            }
        }
        catch (Exception error)
        {
            GD.PushWarning("[SpireAutopilot] ONNX worker: " + error.GetBaseException());
            nativeStatus = "请确认启动器为 ARM64，并重新导入完整的 ONNX 安装包";
            compatibilityIssue = nativeStatus;
        }
        finally
        {
            F("Connected").SetValue(__instance, false);
            localExchange = null;
        }
    }
}
