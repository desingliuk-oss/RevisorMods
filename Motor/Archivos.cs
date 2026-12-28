using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Mono.Cecil;
using Terraria.ModLoader.Core;

namespace RevisorMods.Motor;

/// <summary>Los mods que tModLoader ha encontrado, ya elegida la versión de cada uno, y cuáles se quieren activar.</summary>
public sealed record Entorno(IReadOnlyDictionary<string, ArchivoTmod> Instalados, IReadOnlyCollection<string> Activos);

public sealed record Dependencia(string Mod, Version Pedida, bool Obligatoria);

/// <summary>
/// Un archivo .tmod, leído con el lector del propio tModLoader. Solo se miran sus bytes: nunca se ejecuta su código.
/// </summary>
public sealed class ArchivoTmod
{
	private const BindingFlags Todo = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

	public readonly string Nombre;
	public readonly Version Version, Tml;
	private readonly TmodFile archivo;

	public string NombreVisible { get; private set; }
	public List<Dependencia> Dependencias { get; } = new();

	/// <summary>Abre el archivo aparte, para no estorbar al juego si ese mod está cargado.</summary>
	public ArchivoTmod(TmodFile original)
	{
		archivo = (TmodFile)Activator.CreateInstance(typeof(TmodFile), Todo, null, new object[] { original.path, null, null }, null);
		NombreVisible = Nombre = original.Name;
		Version = LeerVersion(original.Version.ToString());
		Tml = LeerVersion(original.TModLoaderVersion.ToString());
	}

	/// <summary>Completa siempre a cuatro números, para que 1.6 y 1.6.0.0 sean iguales.</summary>
	public static Version LeerVersion(string texto)
	{
		var p = texto.Split('.').Select(x => int.TryParse(x, out int n) ? n : 0).Concat(new int[4]).ToArray();
		return new Version(p[0], p[1], p[2], p[3]);
	}

	public byte[] Leer(string nombre)
	{
		using (archivo.Open())
			return archivo.GetBytes(nombre);
	}

	/// <summary>Lee las dependencias y el nombre visible del archivo interno "Info".</summary>
	public void LeerInfo()
	{
		byte[] datos = Leer("Info");
		if (datos == null)
			return;
		using var r = new BinaryReader(new MemoryStream(datos), Encoding.UTF8);
		try {
			for (string clave = r.ReadString(); clave.Length > 0; clave = r.ReadString()) {
				switch (clave) {
					case "dllReferences" or "modReferences" or "weakReferences" or "sortAfter" or "sortBefore":
						for (string v = r.ReadString(); v.Length > 0; v = r.ReadString()) {
							if (!clave.EndsWith("References") || clave == "dllReferences")
								continue;
							var partes = v.Split('@');
							Dependencias.Add(new Dependencia(partes[0],
								partes.Length > 1 ? LeerVersion(partes[1]) : null, clave == "modReferences"));
						}
						break;
					case "displayName":
						NombreVisible = r.ReadString();
						break;
					case "author" or "version" or "homepage" or "description" or "eacPath" or "buildVersion" or "modSource":
						r.ReadString();
						break;
					case "side":
						r.ReadByte();
						break;
				}
			}
		}
		catch (EndOfStreamException) { }
	}
}

/// <summary>Código compilado de un mod o del juego, preparado para buscar en él.</summary>
public class Ensamblado
{
	public readonly string Nombre;
	public readonly ModuleDefinition Modulo;
	public readonly Dictionary<string, TypeDefinition> Tipos = new();
	private readonly HashSet<string> exportados;
	private readonly Dictionary<string, HashSet<string>> miembros = new();

	protected Ensamblado(string nombre) => Nombre = nombre;

	public Ensamblado(string nombre, byte[] datos)
	{
		Nombre = nombre;
		Modulo = ModuleDefinition.ReadModule(new MemoryStream(datos), new ReaderParameters(ReadingMode.Deferred));
		foreach (var t in Modulo.GetTypes())
			Tipos[t.FullName] = t;
		exportados = Modulo.ExportedTypes.Select(t => t.FullName).ToHashSet();
	}

	public virtual bool Tiene(string clase) => Tipos.ContainsKey(clase);

	public virtual bool Exporta(string clase) => exportados.Contains(clase);

	/// <summary>De qué clase hereda y en qué ensamblado está; null si de ninguna.</summary>
	public virtual (string ens, string clase)? Base(string clase) =>
		Tipos[clase].BaseType?.GetElementType() is { } b ? (Dueno(b), b.FullName) : null;

	public virtual HashSet<string> Miembros(string clase)
	{
		if (!miembros.TryGetValue(clase, out var m)) {
			var t = Tipos[clase];
			miembros[clase] = m = t.Methods.Select(Firma).Concat(t.Fields.Select(Firma)).ToHashSet();
		}
		return m;
	}

	/// <summary>Ensamblado al que pertenece un tipo; el propio si no dice otro.</summary>
	public string Dueno(TypeReference t) => t.Scope is AssemblyNameReference a ? a.Name : Nombre;

	/// <summary>Nombre y firma en un formato igual para lo declarado y para lo usado.</summary>
	public static string Firma(MemberReference m) => m switch {
		FieldReference f => $"{f.Name}:{Tipo(f.FieldType)}",
		MethodReference x => $"{x.Name}:{(x.HasThis ? 'i' : 's')}{x.GenericParameters.Count}"
			+ $"({Tipo(x.ReturnType)};{string.Join(";", x.Parameters.Select(p => Tipo(p.ParameterType)))})",
		_ => m.Name,
	};

	private static string Tipo(TypeReference t) => t switch {
		GenericParameter g => (g.Type == GenericParameterType.Method ? "!!" : "!") + g.Position,
		IModifierType m => Tipo(m.ElementType),
		GenericInstanceType g => $"{Tipo(g.ElementType)}<{string.Join(",", g.GenericArguments.Select(Tipo))}>",
		ArrayType a => $"{Tipo(a.ElementType)}[{a.Rank}]",
		ByReferenceType r => "&" + Tipo(r.ElementType),
		PointerType p => "*" + Tipo(p.ElementType),
		FunctionPointerType => "fn",
		TypeSpecification s => Tipo(s.ElementType),
		_ => t.FullName,
	};
}

/// <summary>
/// El propio juego. No se abre su archivo: ya está en memoria y se le pregunta con reflexión, dando los
/// nombres y las firmas en el mismo formato que <see cref="Ensamblado"/>.
/// </summary>
public sealed class Juego : Ensamblado
{
	private const BindingFlags Todo = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public
		| BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

	private readonly Dictionary<string, Type> tipos = new();
	private readonly HashSet<string> cedidos;
	private readonly Dictionary<string, HashSet<string>> miembros = new();

	public Juego(Assembly juego) : base(juego.GetName().Name)
	{
		foreach (var t in juego.GetTypes())
			tipos[Completo(t)] = t;
		cedidos = juego.GetForwardedTypes().Select(Completo).ToHashSet();
	}

	public override bool Tiene(string clase) => tipos.ContainsKey(clase);

	public override bool Exporta(string clase) => cedidos.Contains(clase);

	public override (string ens, string clase)? Base(string clase)
	{
		var b = tipos[clase].BaseType;
		if (b == null)
			return null;
		if (b.IsGenericType)
			b = b.GetGenericTypeDefinition();
		return (b.Assembly.GetName().Name, Completo(b));
	}

	public override HashSet<string> Miembros(string clase)
	{
		if (!miembros.TryGetValue(clase, out var m)) {
			var t = tipos[clase];
			miembros[clase] = m = t.GetFields(Todo).Select(f => $"{f.Name}:{Tipo(f.FieldType)}")
				.Concat(t.GetMethods(Todo).Select(x => Firma(x, x.ReturnType, x.GetGenericArguments().Length)))
				.Concat(t.GetConstructors(Todo).Select(x => Firma(x, typeof(void), 0))).ToHashSet();
		}
		return m;
	}

	private static string Firma(MethodBase m, Type devuelve, int genericos) =>
		$"{m.Name}:{(m.IsStatic ? 's' : 'i')}{genericos}({Tipo(devuelve)};{string.Join(";", m.GetParameters().Select(p => Tipo(p.ParameterType)))})";

	/// <summary>Como Type.FullName, pero con «/» entre una clase y la que tiene dentro.</summary>
	private static string Completo(Type t) => t.IsNested ? $"{Completo(t.DeclaringType)}/{t.Name}"
		: string.IsNullOrEmpty(t.Namespace) ? t.Name : $"{t.Namespace}.{t.Name}";

	private static string Tipo(Type t)
	{
		if (t.IsGenericParameter)
			return (t.DeclaringMethod != null ? "!!" : "!") + t.GenericParameterPosition;
		if (t.IsArray)
			return $"{Tipo(t.GetElementType())}[{t.GetArrayRank()}]";
		if (t.IsByRef)
			return "&" + Tipo(t.GetElementType());
		if (t.IsPointer)
			return "*" + Tipo(t.GetElementType());
		if (t.IsFunctionPointer)
			return "fn";
		return t.IsGenericType ? $"{Completo(t.GetGenericTypeDefinition())}<{string.Join(",", t.GetGenericArguments().Select(Tipo))}>" : Completo(t);
	}
}
