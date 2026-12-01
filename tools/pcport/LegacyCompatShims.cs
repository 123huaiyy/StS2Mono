using Mono.Cecil;
using Mono.Cecil.Cil;

/// <summary>
/// Injects backward-compatible forwarding overloads directly onto v0.114.0 sts2.dll
/// so older mods (v0.103 / v0.111 / v0.113) succeed not only on direct IL calls
/// but also on Reflection / Harmony AccessTools.Method lookups.
/// </summary>
internal static class LegacyCompatShims
{
    internal static void Inject(ModuleDefinition game, ModuleDefinition fixes)
    {
        int added = 0;

        // 1. CardModel.UpgradeInternal() -> UpgradeInternal(false)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Models.CardModel",
            "UpgradeInternal",
            targetParams: ["System.Boolean"],
            oldParamCount: 0,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_0));

        // 2. CardModel.DowngradeInternal() -> DowngradeInternal(1)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Models.CardModel",
            "DowngradeInternal",
            targetParams: ["System.Int32"],
            oldParamCount: 0,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_1));

        // 3. Creature.DamageBlockInternal(decimal, ValueProp) -> DamageBlockInternal(amount, props, false)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Entities.Creatures.Creature",
            "DamageBlockInternal",
            targetParams: ["System.Decimal", "MegaCrit.Sts2.Core.ValueProps.ValueProp", "System.Boolean"],
            oldParamCount: 2,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_0));

        // 4. Creature.LoseHpInternal(decimal, ValueProp) -> CompatGameShims.LoseHpInternalCompat(this, amount, props)
        added += AddCreatureLoseHpShim(game, fixes);

        // 5. CreatureCmd.LoseMaxHp(PlayerChoiceContext, Creature, decimal, bool) -> LoseMaxHp(ctx, creature, amount, null)
        added += AddLoseMaxHpBoolShim(game);

        // 6. VfxCmd.PlayOnCreature(Creature, string) -> PlayOnCreature(creature, path, false)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Commands.VfxCmd",
            "PlayOnCreature",
            targetParams: ["MegaCrit.Sts2.Core.Entities.Creatures.Creature", "System.String", "System.Boolean"],
            oldParamCount: 2,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_0));

        // 7. VfxCmd.PlayOnCreatureCenter(Creature, string) -> PlayOnCreatureCenter(creature, path, false)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Commands.VfxCmd",
            "PlayOnCreatureCenter",
            targetParams: ["MegaCrit.Sts2.Core.Entities.Creatures.Creature", "System.String", "System.Boolean"],
            oldParamCount: 2,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_0));

        // 8. CardSelectCmd.FromChooseABundleScreen(Player, IReadOnlyList<IReadOnlyList<CardModel>>) -> (..., false)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Commands.CardSelectCmd",
            "FromChooseABundleScreen",
            targetParams: [
                "MegaCrit.Sts2.Core.Entities.Players.Player",
                "System.Collections.Generic.IReadOnlyList`1<System.Collections.Generic.IReadOnlyList`1<MegaCrit.Sts2.Core.Models.CardModel>>",
                "System.Boolean",
            ],
            oldParamCount: 2,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_0));

        // 9. CharacterModel.AddDetailsTo(LocString) -> AddDetailsTo(str, 0)
        added += AddForwardingOverload(
            game,
            "MegaCrit.Sts2.Core.Models.CharacterModel",
            "AddDetailsTo",
            targetParams: [
                "MegaCrit.Sts2.Core.Localization.LocString",
                "MegaCrit.Sts2.Core.Entities.Characters.FoolPronounGuess",
            ],
            oldParamCount: 1,
            pushExtras: (il, _) => il.Emit(OpCodes.Ldc_I4_0));

        // 10. CharacterModel legacy pronoun getters -> GetPronoun(key, Neutral)
        added += AddCharacterPronounGetter(game, "get_PronounSubject", "pronounSubject");
        added += AddCharacterPronounGetter(game, "get_PronounObject", "pronounObject");
        added += AddCharacterPronounGetter(game, "get_PronounPossessive", "pronounPossessive");
        added += AddCharacterPronounGetter(game, "get_PossessiveAdjective", "possessiveAdjective");

        // 11. Player.PopulateCombatState(Rng, CombatState) -> PopulateCombatState(rng, (ICombatState)state)
        added += AddPlayerPopulateCombatStateShim(game);

        Console.WriteLine($"  LegacyCompatShims: injected {added} backward-compatible overload(s) into sts2.dll");
    }

    private static int AddForwardingOverload(
        ModuleDefinition game,
        string typeName,
        string methodName,
        string[] targetParams,
        int oldParamCount,
        Action<ILProcessor, MethodDefinition> pushExtras)
    {
        TypeDefinition? type = game.GetType(typeName);
        if (type == null)
            return 0;

        MethodDefinition? target = type.Methods.FirstOrDefault(m =>
            m.Name == methodName
            && m.Parameters.Count == targetParams.Length
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(targetParams));
        if (target == null)
            return 0;

        string[] oldParamTypes = targetParams.Take(oldParamCount).ToArray();
        bool alreadyExists = type.Methods.Any(m =>
            m.Name == methodName
            && m.HasThis == target.HasThis
            && m.Parameters.Count == oldParamCount
            && m.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(oldParamTypes));
        if (alreadyExists)
            return 0;

        MethodAttributes attrs = MethodAttributes.Public | MethodAttributes.HideBySig;
        if (target.IsStatic)
            attrs |= MethodAttributes.Static;

        var shim = new MethodDefinition(methodName, attrs, target.ReturnType) { HasThis = target.HasThis };
        for (int i = 0; i < oldParamCount; i++)
            shim.Parameters.Add(new ParameterDefinition(target.Parameters[i].Name, ParameterAttributes.None, target.Parameters[i].ParameterType));

        shim.Body = new MethodBody(shim);
        ILProcessor il = shim.Body.GetILProcessor();
        if (shim.HasThis)
            il.Emit(OpCodes.Ldarg_0);
        for (int i = 0; i < oldParamCount; i++)
            il.Emit(OpCodes.Ldarg, shim.Parameters[i]);
        pushExtras(il, target);
        il.Emit(target.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, target);
        il.Emit(OpCodes.Ret);

        type.Methods.Add(shim);
        return 1;
    }

    private static int AddCreatureLoseHpShim(ModuleDefinition game, ModuleDefinition fixes)
    {
        TypeDefinition? creature = game.GetType("MegaCrit.Sts2.Core.Entities.Creatures.Creature");
        TypeDefinition? valueProp = game.GetType("MegaCrit.Sts2.Core.ValueProps.ValueProp");
        TypeDefinition? damageResult = game.GetType("MegaCrit.Sts2.Core.Entities.Creatures.DamageResult");
        MethodDefinition? helper = fixes.GetType("StS2Mono.GameFixes.CompatGameShims")?.Methods.FirstOrDefault(m => m.Name == "LoseHpInternalCompat");
        if (creature == null || valueProp == null || damageResult == null || helper == null)
            return 0;

        bool exists = creature.Methods.Any(m =>
            m.Name == "LoseHpInternal" && m.Parameters.Count == 2
            && m.Parameters[0].ParameterType.FullName == "System.Decimal"
            && m.Parameters[1].ParameterType.FullName == valueProp.FullName);
        if (exists)
            return 0;

        var shim = new MethodDefinition("LoseHpInternal", MethodAttributes.Public | MethodAttributes.HideBySig, damageResult) { HasThis = true };
        shim.Parameters.Add(new ParameterDefinition("amount", ParameterAttributes.None, game.ImportReference(typeof(decimal))));
        shim.Parameters.Add(new ParameterDefinition("props", ParameterAttributes.None, valueProp));
        shim.Body = new MethodBody(shim);
        ILProcessor il = shim.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, game.ImportReference(helper));
        il.Emit(OpCodes.Ret);
        creature.Methods.Add(shim);
        return 1;
    }

    private static int AddLoseMaxHpBoolShim(ModuleDefinition game)
    {
        TypeDefinition? cmd = game.GetType("MegaCrit.Sts2.Core.Commands.CreatureCmd");
        if (cmd == null)
            return 0;

        MethodDefinition? target = cmd.Methods.FirstOrDefault(m =>
            m.Name == "LoseMaxHp" && m.IsStatic && m.Parameters.Count == 4
            && m.Parameters[3].ParameterType.FullName == "MegaCrit.Sts2.Core.Models.CardModel");
        if (target == null)
            return 0;

        bool exists = cmd.Methods.Any(m =>
            m.Name == "LoseMaxHp" && m.IsStatic && m.Parameters.Count == 4
            && m.Parameters[3].ParameterType.FullName == "System.Boolean");
        if (exists)
            return 0;

        var shim = new MethodDefinition("LoseMaxHp", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, target.ReturnType);
        shim.Parameters.Add(new ParameterDefinition(target.Parameters[0].Name, ParameterAttributes.None, target.Parameters[0].ParameterType));
        shim.Parameters.Add(new ParameterDefinition(target.Parameters[1].Name, ParameterAttributes.None, target.Parameters[1].ParameterType));
        shim.Parameters.Add(new ParameterDefinition(target.Parameters[2].Name, ParameterAttributes.None, target.Parameters[2].ParameterType));
        shim.Parameters.Add(new ParameterDefinition("showVfx", ParameterAttributes.None, game.TypeSystem.Boolean));
        shim.Body = new MethodBody(shim);
        ILProcessor il = shim.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        cmd.Methods.Add(shim);
        return 1;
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

    private static int AddPlayerPopulateCombatStateShim(ModuleDefinition game)
    {
        TypeDefinition? player = game.GetType("MegaCrit.Sts2.Core.Entities.Players.Player");
        TypeDefinition? combatState = game.GetType("MegaCrit.Sts2.Core.Combat.CombatState");
        if (player == null || combatState == null)
            return 0;

        MethodDefinition? target = player.Methods.FirstOrDefault(m =>
            m.Name == "PopulateCombatState" && m.Parameters.Count == 2
            && m.Parameters[1].ParameterType.FullName == "MegaCrit.Sts2.Core.Combat.ICombatState");
        if (target == null)
            return 0;

        bool exists = player.Methods.Any(m =>
            m.Name == "PopulateCombatState" && m.Parameters.Count == 2
            && m.Parameters[1].ParameterType.FullName == combatState.FullName);
        if (exists)
            return 0;

        var shim = new MethodDefinition("PopulateCombatState", MethodAttributes.Public | MethodAttributes.HideBySig, target.ReturnType) { HasThis = true };
        shim.Parameters.Add(new ParameterDefinition(target.Parameters[0].Name, ParameterAttributes.None, target.Parameters[0].ParameterType));
        shim.Parameters.Add(new ParameterDefinition("combatState", ParameterAttributes.None, combatState));
        shim.Body = new MethodBody(shim);
        ILProcessor il = shim.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, target);
        il.Emit(OpCodes.Ret);
        player.Methods.Add(shim);
        return 1;
    }
}
