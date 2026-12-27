using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Mono.Cecil;

namespace RevisorMods.Motor;

/// <summary>Dónde están las cosas y qué mods se quieren activar.</summary>
public sealed record Entorno(string RutaJuego, Version Tml, string CarpetaMods,
	string CarpetaWorkshop, string Modpack, IReadOnlyCollection<string> Activos);

public sealed record Dependencia(string Mod, Version Pedida, bool Obligatoria);

/// <summary>Un archivo .tmod. Solo se leen sus bytes: nunca se ejecuta su código.</summary>
public sealed class ArchivoTmod
{
	public readonly string Ruta, Origen, Nombre;
	public readonly Version Version, Tml;
	private readonly Dictionary<string, (long posicion, int normal, int comprimido)> indice = new();
	private readonly long inicio;

	public string NombreVisible { get; private set; }
	public List<Dependencia> Dependencias { get; } = new();

	public ArchivoTmod(string ruta, string origen)
	{
		Ruta = ruta;
		Origen = origen;
		using var r = new BinaryReader(File.OpenRead(ruta), Encoding.UTF8);
		if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "TMOD")
			throw new InvalidDataException("No es un .tmod");
		Tml = LeerVersion(r.ReadString());
		r.BaseStream.Seek(20 + 256 + 4, SeekOrigin.Current); // huella, firma y tamaño
		Nombre = r.ReadString();
		Version = LeerVersion(r.ReadString());
		long posicion = 0;
		for (int n = r.ReadInt32(); n > 0; n--) {
			string archivo = r.ReadString();
			int normal = r.ReadInt32(), comprimido = r.ReadInt32();
			indice[archivo] = (posicion, normal, comprimido);
			posicion += comprimido;
		}
		inicio = r.BaseStream.Position;
		NombreVisible = Nombre;
	}

	/// <summary>Completa siempre a cuatro números, para que 1.6 y 1.6.0.0 sean iguales.</summary>
	public static Version LeerVersion(string texto)
	{
		var p = texto.Split('.').Select(x => int.TryParse(x, out int n) ? n : 0).Concat(new int[4]).ToArray();
		return new Version(p[0], p[1], p[2], p[3]);
	}

	public byte[] Leer(string archivo)
	{
		if (!indice.TryGetValue(archivo, out var e))
			return null;
		using var f = File.OpenRead(Ruta);
		f.Seek(inicio + e.posicion, SeekOrigin.Begin);
		var datos = new byte[e.comprimido];
		f.ReadExactly(datos);
		if (e.normal == e.comprimido)
			return datos;
		var salida = new byte[e.normal];
		using var d = new DeflateStream(new MemoryStream(datos), CompressionMode.Decompress);
		d.ReadExactly(salida);
		return salida;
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
public sealed class Ensamblado
{
	public readonly string Nombre;
	public readonly ModuleDefinition Modulo;
	public readonly Dictionary<string, TypeDefinition> Tipos = new();
	public readonly HashSet<string> Exportados;
	private readonly Dictionary<string, HashSet<string>> miembros = new();

	public Ensamblado(string nombre, byte[] datos)
	{
		Nombre = nombre;
		Modulo = ModuleDefinition.ReadModule(new MemoryStream(datos), new ReaderParameters(ReadingMode.Deferred));
		foreach (var t in Modulo.GetTypes())
			Tipos[t.FullName] = t;
		Exportados = Modulo.ExportedTypes.Select(t => t.FullName).ToHashSet();
	}

	public HashSet<string> Miembros(string clase)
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

public static class Selector
{
	private static readonly Version Terraria144 = new(2023, 0, 0, 0);

	/// <summary>Elige los mismos archivos que tModLoader: manda el modpack y luego la versión más nueva.</summary>
	public static Dictionary<string, ArchivoTmod> Elegir(Entorno e)
	{
		var fuentes = new List<(string origen, string carpeta, SearchOption opcion)> {
			("Local", e.CarpetaMods, SearchOption.TopDirectoryOnly),
			("Workshop", e.CarpetaWorkshop, SearchOption.AllDirectories),
		};
		if (!string.IsNullOrEmpty(e.Modpack))
			fuentes.Add(("Modpack", Path.Combine(e.Modpack, "Mods"), SearchOption.TopDirectoryOnly));

		var elegidos = new Dictionary<string, ArchivoTmod>();
		foreach (var (origen, carpeta, opcion) in fuentes) {
			if (string.IsNullOrEmpty(carpeta) || !Directory.Exists(carpeta))
				continue;
			foreach (string ruta in Directory.EnumerateFiles(carpeta, "*.tmod", opcion)) {
				ArchivoTmod a;
				try {
					a = new ArchivoTmod(ruta, origen);
				}
				catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) {
					continue; // descarga a medias o archivo dañado
				}
				if (a.Tml < Terraria144 || a.Tml > e.Tml)
					continue;
				if (!elegidos.TryGetValue(a.Nombre, out var otro) || Prioridad(a).CompareTo(Prioridad(otro)) > 0)
					elegidos[a.Nombre] = a;
			}
		}
		return elegidos;
	}

	private static (bool, Version, Version, bool) Prioridad(ArchivoTmod a) =>
		(a.Origen == "Modpack", a.Version, a.Tml, a.Origen == "Local");
}
