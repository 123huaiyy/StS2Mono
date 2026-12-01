using Mono.Cecil;
using Mono.Cecil.Cil;

/// <summary>
/// Injects ONLY non-colliding backward-compatible members onto v0.114.0 sts2.dll.
///
/// NOTE: Never inject same-name overloads for methods that already exist in v0.114.0
/// (such as CardModel.UpgradeInternal / DowngradeInternal, Creature.LoseHpInternal, etc.),
/// because Harmony patches like [HarmonyPatch(typeof(CardModel), "UpgradeInternal")] (used by BaseLib)
/// look up the method by name without parameter types and throw AmbiguousMatchException!
/// All drifted method-signature adaptations are handled per-mod at load time by ModCompatRewriter.
/// </summary>
internal static class LegacyCompatShims
{
    internal static void Inject(ModuleDefinition game, ModuleDefinition fixes)
    {
        _ = fixes;
        int added = 0;

        // CharacterModel legacy pronoun getters (removed in v0.114.0 -> unique names, zero Harmony ambiguity)
        added += AddCharacterPronounGetter(game, "get_PronounSubject", "pronounSubject");
        added += AddCharacterPronounGetter(game, "get_PronounObject", "pronounObject");
        added += AddCharacterPronounGetter(game, "get_PronounPossessive", "pronounPossessive");
        added += AddCharacterPronounGetter(game, "get_PossessiveAdjective", "possessiveAdjective");

        Console.WriteLine($"  LegacyCompatShims: injected {added} non-colliding backward-compatible member(s) into sts2.dll");
    }

    private static int AddCharacterPronounGetter(ModuleDefinition game, string getterName, string pronounKey)
    {
        TypeDefinition? ch = game.GetType("MegaCrit.Sts2.Core.Models.CharacterModel");
        if (ch == null || ch.Methods.Any(m => m.Name == getterName && m.Parameters.Count == 0))
            return 0;

        MethodDefinition? getPronoun = ch.Methods.FirstOrDefault(m =>
            m.Name == "GetPronoun" && m.Parameters.Count == 2
            && m.Parameters[0].ParameterType.FullName == "System.String");
        if (getPronoun == null)
            return 0;

        var shim = new MethodDefinition(
            getterName,
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.NewSlot | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
            getPronoun.ReturnType)
        {
            HasThis = true,
        };
        shim.Body = new MethodBody(shim);
        ILProcessor il = shim.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, pronounKey);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(getPronoun.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getPronoun);
        il.Emit(OpCodes.Ret);
        ch.Methods.Add(shim);
        return 1;
    }
}
