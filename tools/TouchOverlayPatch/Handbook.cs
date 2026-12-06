using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Handbook
{
    // GuiDialogHandbook.FilterItems calls this helper three times per page when
    // opening the overview or clearing the search field. For an empty query the
    // API builds "()", which matches every UTF-16 boundary including the end.
    // Matches(...).Count retains a Match object for every one of those positions.
    public static void Apply(ModuleDefinition module)
    {
        var dialog = module.GetType("Vintagestory.API.Client.GuiDialog");
        var count = dialog.Methods.Single(m => m.Name == "CountMatches");
        var body = count.Body.Instructions;
        if (!count.IsStatic || body.Count != 5 || body[0].OpCode != OpCodes.Ldarg_1 ||
            body[1].OpCode != OpCodes.Ldarg_0 || body[2].Operand is not MethodReference matches ||
            matches.FullName != "System.Text.RegularExpressions.MatchCollection System.Text.RegularExpressions.Regex::Matches(System.String)" ||
            body[3].Operand is not MethodReference { Name: "get_Count", DeclaringType.Name: "MatchCollection" } ||
            body[4].OpCode != OpCodes.Ret)
            throw new InvalidDataException("Unexpected 1.22.7 dialog search implementation.");

        // Reuse the imported client's .NET 10 type scopes, including on Mono.
        var refs = module.GetMemberReferences().OfType<MethodReference>().ToArray();
        MethodReference Member(string signature) => refs.First(m => m.FullName == signature);
        var regex = matches.DeclaringType;
        var span = module.GetTypeReferences().Single(t => t.FullName == "System.TimeSpan");
        var timeout = new MethodReference("get_MatchTimeout", span, regex) { HasThis = true };
        var infinite = new FieldReference("InfiniteMatchTimeout", span, regex);
        var different = new MethodReference("op_Inequality", module.TypeSystem.Boolean, span);
        different.Parameters.Add(new ParameterDefinition(span));
        different.Parameters.Add(new ParameterDefinition(span));
        var countOnly = new MethodReference("Count", module.TypeSystem.Int32, regex) { HasThis = true };
        countOnly.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));

        var il = count.Body.GetILProcessor();
        var original = body[0];
        var search = il.Create(OpCodes.Ldarg_1);
        void Before(Instruction i) => il.InsertBefore(original, i);

        // Keep the stock behavior for null inputs, custom Regex implementations
        // and time-limited searches (whose timeout checks depend on traversal).
        Before(il.Create(OpCodes.Ldarg_0));
        Before(il.Create(OpCodes.Brfalse_S, original));
        Before(il.Create(OpCodes.Ldarg_1));
        Before(il.Create(OpCodes.Brfalse_S, original));
        Before(il.Create(OpCodes.Ldarg_1));
        Before(il.Create(OpCodes.Callvirt, Member("System.Type System.Object::GetType()")));
        Before(il.Create(OpCodes.Ldtoken, regex));
        Before(il.Create(OpCodes.Call, Member("System.Type System.Type::GetTypeFromHandle(System.RuntimeTypeHandle)")));
        Before(il.Create(OpCodes.Bne_Un_S, original));
        Before(il.Create(OpCodes.Ldarg_1));
        Before(il.Create(OpCodes.Callvirt, timeout));
        Before(il.Create(OpCodes.Ldsfld, infinite));
        Before(il.Create(OpCodes.Call, different));
        Before(il.Create(OpCodes.Brtrue_S, original));

        Before(il.Create(OpCodes.Ldarg_1));
        Before(il.Create(OpCodes.Callvirt, Member("System.String System.Object::ToString()")));
        Before(il.Create(OpCodes.Ldstr, "()"));
        Before(il.Create(OpCodes.Call, Member("System.Boolean System.String::op_Equality(System.String,System.String)")));
        Before(il.Create(OpCodes.Brfalse_S, search));
        Before(il.Create(OpCodes.Ldarg_0));
        Before(il.Create(OpCodes.Callvirt, Member("System.Int32 System.String::get_Length()")));
        Before(il.Create(OpCodes.Ldc_I4_1));
        Before(il.Create(OpCodes.Add));
        Before(il.Create(OpCodes.Ret));

        // Regular queries still use the supplied expression with all its flags.
        Before(search);
        Before(il.Create(OpCodes.Ldarg_0));
        Before(il.Create(OpCodes.Callvirt, countOnly));
        Before(il.Create(OpCodes.Ret));
    }
}
