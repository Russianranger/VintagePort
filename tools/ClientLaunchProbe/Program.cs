using Mono.Cecil;
using Mono.Cecil.Cil;

// Modify only a disposable renderer. Keep the actual Linux entry assembly,
// argument parser, ClientProgram.Start, ClientLogger and generated API intact
// through the point where the game would first open its native platform.
const string renderer = "TouchController.VintagestoryLib.dll";
using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory("Lib");
using var module = ModuleDefinition.ReadModule(renderer,
    new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
var program = module.GetType("Vintagestory.Client.ClientProgram");
var start = program.Methods.Single(m => m.Name == "Start");
var logger = start.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
    i.Operand is MethodReference { DeclaringType.FullName: "Vintagestory.ClientLogger" });
var platform = start.Body.Instructions.Single(i => i.OpCode == OpCodes.Newobj &&
    i.Operand is MethodReference { DeclaringType.Name: "ClientPlatformWindows" });
if (logger.Offset >= platform.Offset || platform.Previous.OpCode != OpCodes.Ldsfld ||
    platform.Previous.Operand is not FieldReference { Name: "logger" } ||
    platform.Previous.Previous.Operand is not MethodReference { Name: "set_TraceLog" })
    throw new InvalidDataException("Expected client logging before the first platform constructor.");
var refs = module.GetMemberReferences().OfType<MethodReference>().ToArray();
var clean = refs.First(m => m.FullName == "System.String Vintagestory.API.Common.LoggerBase::CleanStackTrace(System.String)");
var print = refs.First(m => m.FullName == "System.Void System.Console::WriteLine(System.String)");
// At least 150 characters bypass the game's normal short-trace expansion.
string trace = string.Concat(Enumerable.Repeat("   at Vintagestory.Client.ClientProgram.Start() in /test/client.cs:line 11", 4));
File.WriteAllText("expected-trace.txt", trace);
var il = start.Body.GetILProcessor();
var stop = platform.Previous;
il.InsertBefore(stop, il.Create(OpCodes.Ldstr, trace));
il.InsertBefore(stop, il.Create(OpCodes.Call, clean));
il.InsertBefore(stop, il.Create(OpCodes.Call, print));
il.InsertBefore(stop, il.Create(OpCodes.Ret));

// Do not contact a running game or open a crash dialog on the host.
var uri = module.GetType("Vintagestory.Client.UriHandler");
foreach (string name in new[] { "TryConnectClientPipe", "StartPipeServer" })
{
    var method = uri.Methods.Single(m => m.Name == name);
    method.Body = new MethodBody(method);
    var stub = method.Body.GetILProcessor();
    if (name == "TryConnectClientPipe") stub.Emit(OpCodes.Ldc_I4_0);
    stub.Emit(OpCodes.Ret);
}
var unhandled = program.Methods.Single(m => m.Name == "HandleUnhandledException");
unhandled.Body = new MethodBody(unhandled);
unhandled.Body.GetILProcessor().Emit(OpCodes.Ret);
var report = module.GetType("Vintagestory.ClientNative.CrashReporter").Methods.Single(m => m.Name == "Start");
var invoke = report.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
    .First(m => m.DeclaringType.FullName == "System.Threading.ThreadStart" && m.Name == "Invoke");
report.Body = new MethodBody(report);
var run = report.Body.GetILProcessor();
run.Emit(OpCodes.Ldarg_1);
run.Emit(OpCodes.Callvirt, invoke);
run.Emit(OpCodes.Ret);
module.Write(renderer);
