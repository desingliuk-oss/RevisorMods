using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace RevisorMods.Motor;

public enum Aspecto { Comportamiento, Estadisticas, Uso, Combate, Botin, Tienda, Descripcion, Apariencia, Otros }

/// <summary>Un objeto o NPC: del juego (Id) o de otro mod (Mod y Nombre).</summary>
public readonly record struct Clave(int Id, string Mod = null, string Nombre = null);

/// <summary>Lo que toca un mod.</summary>
public sealed class Huella
{
	public readonly Dictionary<Clave, HashSet<Aspecto>> Npcs = new(), Objetos = new();
	public readonly List<string> JefesNuevos = new();
	public readonly Dictionary<string, int> Contenido = new();
	public bool CreaMundo, CambiaHardmode;
}

/// <summary>
/// Busca en el código comparaciones como "si este NPC es el Rey slime...".
/// Eso indica que el mod lo trata de forma especial, no cuánto lo cambia.
/// </summary>
public sealed class Explorador
{
	private const string ML = "Terraria.ModLoader.";
	private static readonly HashSet<string> Raices = new[] { "GlobalItem", "GlobalNPC", "ModItem", "ModNPC",
		"ModTile", "ModWall", "ModSystem" }.Select(n => ML + n).ToHashSet();

	private static readonly (Aspecto, Regex)[] AspectosNpc = {
		(Aspecto.Comportamiento, R("(Pre|Post)?AI|CheckActive|CheckDead")),
		(Aspecto.Estadisticas, R(@"Set(Static)?Defaults\w*|ApplyDifficultyAndPlayerScaling|OnSpawn")),
		(Aspecto.Botin, R("ModifyNPCLoot|OnKill|PreKill|SpecialOnKill")),
		(Aspecto.Combate, R(@"Modify\w*Hit\w*|On\w*Hit\w*|Can\w*Hit\w*|UpdateLifeRegen|HitEffect")),
		(Aspecto.Tienda, R(@"Modify(Active)?Shop|SetupTravelShop|BuffTownNPC|TownNPC\w+")),
		(Aspecto.Apariencia, R(@"(Pre|Post)Draw|DrawEffects|FindFrame|GetAlpha|BossHead\w+")),
	};
	private static readonly (Aspecto, Regex)[] AspectosObjeto = {
		(Aspecto.Estadisticas, R(@"Set(Static)?Defaults\w*|ModifyWeapon\w+|ModifyItemScale")),
		(Aspecto.Uso, R(@"\w*Use\w*|\w*Shoot\w*|HoldItem|Update(Accessory|Equip|ArmorSet|Inventory)|IsArmorSet|"
			+ @"(Modify|On|Can)\w*Hit\w*|CanEquip\w*|\w*Wing\w*|\w*ConsumeAmmo")),
		(Aspecto.Botin, R(@"ModifyItemLoot|\w*RightClick")),
		(Aspecto.Descripcion, R("ModifyTooltips")),
		(Aspecto.Apariencia, R(@"(Pre|Post)Draw\w*|GetAlpha")),
	};

	private static Regex R(string patron) => new($"^(?:Safe)?(?:{patron})$", RegexOptions.CultureInvariant);

	private readonly Ensamblado dll;
	private readonly IReadOnlyDictionary<string, Ensamblado> todos;

	public Explorador(Ensamblado dll, IReadOnlyDictionary<string, Ensamblado> todos)
	{
		this.dll = dll;
		this.todos = todos;
	}

	public Huella Explorar()
	{
		var h = new Huella();
		foreach (var clase in dll.Tipos.Values) {
			string raiz = Raiz(clase);
			switch (raiz) {
				case null:
					Infernum(clase, h);
					continue;
				case "GlobalNPC" or "GlobalItem":
					Global(clase, raiz == "GlobalNPC", h);
					continue;
				case "ModSystem":
					h.CreaMundo |= clase.Methods.Any(m => m.Name is "ModifyWorldGenTasks" or "PreWorldGen" or "PostWorldGen");
					h.CambiaHardmode |= clase.Methods.Any(m => m.Name == "ModifyHardmodeTasks");
					break;
				case "ModNPC" when clase.Methods.Any(m => m.Name == "SetDefaults" && EsJefe(m)):
					h.JefesNuevos.Add(clase.FullName[(clase.FullName.LastIndexOf('.') + 1)..]);
					break;
			}
			h.Contenido[raiz] = h.Contenido.GetValueOrDefault(raiz) + 1;
		}
		h.JefesNuevos.Sort(StringComparer.Ordinal);
		return h;
	}

	/// <summary>¿Es un GlobalNPC, un ModItem...? Sube por la herencia, también a otros mods.</summary>
	private string Raiz(TypeDefinition clase)
	{
		var actual = dll;
		for (int i = 0; i < 20 && clase?.BaseType != null; i++) {
			var b = clase.BaseType.GetElementType();
			if (Raices.Contains(b.FullName))
				return b.FullName[ML.Length..];
			if (!todos.TryGetValue(actual.Dueno(b), out actual))
				return null;
			clase = actual.Tipos.GetValueOrDefault(b.FullName);
		}
		return null;
	}

	// --- Lectura de instrucciones -----------------------------------------

	private static int? Constante(Instruction i) => i?.OpCode.Code switch {
		Code.Ldc_I4 => (int)i.Operand,
		Code.Ldc_I4_S => (sbyte)i.Operand,
		>= Code.Ldc_I4_M1 and <= Code.Ldc_I4_8 => i.OpCode.Code - Code.Ldc_I4_0,
		_ => null,
	};

	private static int? Guarda(Instruction i) => i?.OpCode.Code switch {
		>= Code.Stloc_0 and <= Code.Stloc_3 => i.OpCode.Code - Code.Stloc_0,
		Code.Stloc or Code.Stloc_S => ((VariableDefinition)i.Operand).Index,
		_ => null,
	};

	private static int? Lee(Instruction i) => i?.OpCode.Code switch {
		>= Code.Ldloc_0 and <= Code.Ldloc_3 => i.OpCode.Code - Code.Ldloc_0,
		Code.Ldloc or Code.Ldloc_S => ((VariableDefinition)i.Operand).Index,
		_ => null,
	};

	private static bool EsIgualdad(Instruction i) =>
		i?.OpCode.Code is Code.Beq or Code.Beq_S or Code.Bne_Un or Code.Bne_Un_S or Code.Ceq;

	private static bool EsRango(Instruction i) =>
		i?.OpCode.Code is Code.Ble_Un or Code.Ble_Un_S or Code.Bgt_Un or Code.Bgt_Un_S;

	private static bool EsLlamada(Instruction i) => i?.OpCode.Code is Code.Call or Code.Callvirt;

	/// <summary>ModContent.NPCType&lt;X&gt;() -> (mod, X)</summary>
	private Clave? Contenido(Instruction i)
	{
		if (i.Operand is not GenericInstanceMethod g || g.DeclaringType.FullName != ML + "ModContent"
			|| g.Name is not ("ItemType" or "NPCType") || g.GenericArguments[0] is GenericParameter)
			return null;
		var t = g.GenericArguments[0].GetElementType();
		return new Clave(0, dll.Dueno(t), t.FullName[(t.FullName.LastIndexOf('.') + 1)..]);
	}

	private static bool EsDiccionario(MemberReference m) => m.DeclaringType.FullName.Contains("Dictionary`2");

	/// <summary>Números de objeto o NPC con los que esta función compara "type".</summary>
	private HashSet<Clave> Ids(MethodDefinition metodo, bool deNpc)
	{
		var hallados = new HashSet<Clave>();
		if (!metodo.HasBody)
			return hallados;
		var ins = metodo.Body.Instructions;
		string dueno = deNpc ? "Terraria.NPC" : "Terraria.Item";
		var variables = new HashSet<int>();
		bool previa = false, porLista = false;
		Instruction En(int k) => k >= 0 && k < ins.Count ? ins[k] : null;
		void Anotar(int? n) { if (n is int v && v != 0) hallados.Add(new Clave(v)); }

		for (int i = 0; i < ins.Count; i++) {
			var actual = ins[i];
			bool carga = false;
			if (actual.Operand is MemberReference m && (EsLlamada(actual) || actual.OpCode.Code is Code.Ldfld or Code.Newobj)) {
				if (actual.OpCode.Code != Code.Newobj)
					carga = m.DeclaringType?.FullName == dueno && m.Name is "type" or "netID"
						|| deNpc && m.Name == "get_NpcType";
				// Listas del tipo {objeto: cambio}, como las que usa Calamity.
				if (m.DeclaringType != null && EsDiccionario(m) && (m.Name == "Add" || actual.OpCode.Code == Code.Newobj)
					&& En(i + 1)?.OpCode.Code == Code.Dup)
					Anotar(Constante(En(i + 2)));
				// Fargo's Souls declara sus NPC con MatchType(número) o MatchTypeRange(lista).
				if (deNpc && EsLlamada(actual) && m.Name == "MatchType")
					Anotar(Constante(En(i - 1)));
				porLista |= deNpc && EsLlamada(actual) && m.Name == "MatchTypeRange";
			}
			if (Guarda(actual) is int g && !previa)
				variables.Remove(g);
			if (Lee(actual) is int l && variables.Contains(l))
				carga = true;
			previa = carga;
			if (!carga)
				continue;

			if (Guarda(En(i + 1)) is int destino) {
				variables.Add(destino);
				continue;
			}
			if (Constante(En(i + 1)) is not int n) {
				if (En(i + 1)?.OpCode.Code == Code.Call && EsIgualdad(En(i + 2)) && Contenido(En(i + 1)) is Clave c)
					hallados.Add(c);
				else if (En(i + 1)?.OpCode.Code == Code.Switch)
					Casos(En(i + 1), 0, Anotar);
			}
			else if (EsIgualdad(En(i + 2)))
				Anotar(n);
			else if (En(i + 2)?.OpCode.Code == Code.Sub && En(i + 3)?.OpCode.Code == Code.Switch)
				Casos(En(i + 3), n, Anotar);
			else if (En(i + 2)?.OpCode.Code == Code.Sub && EsRango(En(i + 4)) && Constante(En(i + 3)) is int hasta and >= 0 and <= 20)
				for (int k = 0; k <= hasta; k++)
					Anotar(n + k);
		}
		if (porLista) {
			for (int i = 0; i < ins.Count; i++) {
				if (ins[i].OpCode.Code == Code.Ldtoken && ins[i].Operand is FieldDefinition { InitialValue: { Length: > 0 } datos })
					for (int k = 0; k + 4 <= datos.Length; k += 4)
						Anotar(BitConverter.ToInt32(datos, k));
				else if (ins[i].OpCode.Code == Code.Stelem_I4)
					Anotar(Constante(En(i - 1)));
			}
		}
		return hallados;
	}

	/// <summary>Casos de un switch, sin los que van al "por defecto".</summary>
	private static void Casos(Instruction sw, int inicio, Action<int?> anotar)
	{
		var destinos = (Instruction[])sw.Operand;
		var defecto = sw.Next?.OpCode.Code is Code.Br or Code.Br_S ? (Instruction)sw.Next.Operand : sw.Next;
		for (int j = 0; j < destinos.Length; j++)
			if (destinos[j] != defecto)
				anotar(inicio + j);
	}

	private static bool EsJefe(MethodDefinition m) => m.HasBody && m.Body.Instructions.Any(i =>
		i.OpCode.Code == Code.Stfld && i.Operand is FieldReference { Name: "boss" } f
		&& f.DeclaringType.FullName == "Terraria.NPC" && i.Previous?.OpCode.Code == Code.Ldc_I4_1);

	/// <summary>Infernum reescribe jefes con clases propias: NPCOverrideType => número.</summary>
	private void Infernum(TypeDefinition clase, Huella h)
	{
		var m = clase.Methods.FirstOrDefault(x => x.Name == "get_NPCOverrideType");
		if (m is not { HasBody: true } || m.Body.Instructions.Count != 2)
			return;
		var i = m.Body.Instructions[0];
		Clave? c = Constante(i) is int n ? new Clave(n) : EsLlamada(i) ? Contenido(i) : null;
		if (c is Clave k && k != default)
			Sumar(h.Npcs, k, new[] { Aspecto.Comportamiento });
	}

	private void Global(TypeDefinition clase, bool deNpc, Huella h)
	{
		var tabla = deNpc ? AspectosNpc : AspectosObjeto;
		var aspectos = new Dictionary<MethodDefinition, HashSet<Aspecto>>();
		var llamados = new Dictionary<MethodDefinition, HashSet<MethodDefinition>>();
		foreach (var m in clase.Methods) {
			aspectos[m] = tabla.Where(a => a.Item2.IsMatch(m.Name)).Select(a => a.Item1).ToHashSet();
			if (!m.HasBody)
				continue;
			foreach (var i in m.Body.Instructions)
				if (EsLlamada(i) && i.Operand is MethodDefinition d && d.DeclaringType == clase) {
					if (!llamados.TryGetValue(d, out var origenes))
						llamados[d] = origenes = new();
					origenes.Add(m);
				}
		}
		// Una función auxiliar hereda el significado de quien la llama.
		var auxiliares = llamados.Where(x => aspectos[x.Key].Count == 0).ToList();
		for (int vuelta = 0; vuelta < 3; vuelta++)
			foreach (var (m, origenes) in auxiliares)
				foreach (var o in origenes)
					aspectos[m].UnionWith(aspectos[o]);

		var destino = deNpc ? h.Npcs : h.Objetos;
		var todosAspectos = aspectos.Values.SelectMany(a => a).ToHashSet();
		foreach (var m in clase.Methods) {
			// Si la clase entera se limita a unos NPC u objetos, todo lo suyo les afecta.
			var a = m.Name is "AppliesToEntity" or "CreateMatcher" ? todosAspectos : aspectos[m];
			foreach (var id in Ids(m, deNpc))
				Sumar(destino, id, a.Count > 0 ? a : new[] { Aspecto.Otros });
		}
	}

	private static void Sumar(Dictionary<Clave, HashSet<Aspecto>> destino, Clave clave, IEnumerable<Aspecto> aspectos)
	{
		if (!destino.TryGetValue(clave, out var s))
			destino[clave] = s = new();
		s.UnionWith(aspectos);
	}
}
