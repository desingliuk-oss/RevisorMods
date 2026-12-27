using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Mono.Cecil;

namespace RevisorMods.Motor;

public enum TipoMotivo { NoInstalado, FaltaDependencia, VersionDistinta, PiezasAusentes, Ilegible }

public sealed record Motivo(TipoMotivo Tipo, string Otro = null, Version Pedida = null, Version Hay = null,
	IReadOnlyList<string> Piezas = null);

public sealed record Fallo(string Mod, ArchivoTmod Archivo, List<Motivo> Motivos);

public sealed record Elemento(Clave Clave, SortedDictionary<Aspecto, SortedSet<string>> Aspectos)
{
	/// <summary>Aspectos en los que dos mods pueden pisarse. El botín o los textos suelen sumarse.</summary>
	public bool SePisa(Aspecto a) =>
		a is Aspecto.Comportamiento or Aspecto.Estadisticas or Aspecto.Uso && Aspectos[a].Count > 1;

	public bool Coincide => Aspectos.Keys.Any(SePisa);
}

/// <summary>Resultado completo, sin textos: la ventana los pone en el idioma del jugador.</summary>
public sealed class Revision
{
	public readonly Dictionary<string, ArchivoTmod> Archivos = new();
	public readonly List<string> Mods = new();
	public readonly List<Fallo> Fallos = new();
	public readonly Dictionary<string, Huella> Huellas = new();
	public List<Elemento> Npcs = new(), Objetos = new();
	/// <summary>Jefe del juego (su NPC principal) y qué mods lo tocan.</summary>
	public List<Elemento> Jefes = new();
	public List<(string nombre, List<string> mods)> JefesRepetidos = new();
	public List<(string mod, List<string> jefes)> JefesNuevos = new();

	public string Visible(string mod) => Archivos.TryGetValue(mod, out var a) ? Limpiar(a.NombreVisible) : mod;

	/// <summary>¿Alguno de los dos declara al otro como dependencia?</summary>
	public bool SeConocen(string a, string b) => Declara(a, b) || Declara(b, a);

	private bool Declara(string a, string b) =>
		Archivos.TryGetValue(a, out var x) && x.Dependencias.Any(d => d.Mod == b);

	/// <summary>Quita las etiquetas de color del nombre: "[c/FF0000:Hola]" -> "Hola".</summary>
	private static string Limpiar(string s)
	{
		s = Regex.Replace(s, @"\[c/[0-9a-fA-F]+:([^\]]*)\]", "$1");
		return Regex.Replace(s, @"\[\w+(/[^:\]]*)?:[^\]]*\]", "").Trim();
	}

	public static string Separar(string nombre) =>
		Regex.Replace(nombre.Replace('/', ' ').Replace('_', ' '), "(?<=[a-z])(?=[A-Z0-9])", " ");
}

public static class Revisor
{
	// NPC principal de cada jefe, en orden de progresión, y sus partes.
	private static readonly (int jefe, int[] partes)[] Jefes = {
		(50, new int[0]), (4, new int[0]), (13, new[] { 14, 15 }), (266, new[] { 267 }), (222, new int[0]),
		(35, new[] { 36 }), (668, new int[0]), (113, new[] { 114 }), (657, new int[0]), (125, new[] { 126 }),
		(134, new[] { 135, 136 }), (127, new[] { 128, 129, 130, 131 }), (262, new int[0]),
		(245, new[] { 246, 247, 248, 249 }), (370, new int[0]), (636, new int[0]), (439, new int[0]),
		(398, new[] { 396, 397, 400 }),
	};

	public static Revision Revisar(Entorno e, CancellationToken parar = default)
	{
		var r = new Revision();
		var instalados = Selector.Elegir(e);
		var dlls = new Dictionary<string, Ensamblado> {
			["tModLoader"] = new("tModLoader", File.ReadAllBytes(e.RutaJuego)),
		};
		var ilegibles = new HashSet<string>();
		foreach (string mod in e.Activos.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)) {
			parar.ThrowIfCancellationRequested();
			r.Mods.Add(mod);
			if (!instalados.TryGetValue(mod, out var a))
				continue;
			r.Archivos[mod] = a;
			try {
				a.LeerInfo();
				if (a.Leer(mod + ".dll") is byte[] datos)
					dlls[mod] = new Ensamblado(mod, datos);
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or BadImageFormatException) {
				ilegibles.Add(mod);
			}
		}

		foreach (string mod in r.Mods) {
			parar.ThrowIfCancellationRequested();
			var motivos = Predecir(mod, r, dlls, ilegibles);
			if (motivos.Count > 0)
				r.Fallos.Add(new Fallo(mod, r.Archivos.GetValueOrDefault(mod), motivos));
			if (dlls.TryGetValue(mod, out var dll))
				r.Huellas[mod] = new Explorador(dll, dlls).Explorar();
		}
		r.Npcs = Juntar(r, h => h.Npcs);
		r.Objetos = Juntar(r, h => h.Objetos);
		AgruparJefes(r);
		return r;
	}

	// --- Fallos -----------------------------------------------------------

	private static List<Motivo> Predecir(string mod, Revision r, Dictionary<string, Ensamblado> dlls, HashSet<string> ilegibles)
	{
		var motivos = new List<Motivo>();
		if (!r.Archivos.TryGetValue(mod, out var a)) {
			motivos.Add(new Motivo(TipoMotivo.NoInstalado));
			return motivos;
		}
		if (ilegibles.Contains(mod)) {
			motivos.Add(new Motivo(TipoMotivo.Ilegible));
			return motivos;
		}
		foreach (var d in a.Dependencias) {
			if (!r.Archivos.TryGetValue(d.Mod, out var otro)) {
				if (d.Obligatoria)
					motivos.Add(new Motivo(TipoMotivo.FaltaDependencia, d.Mod, d.Pedida));
			}
			else if (d.Pedida != null && (otro.Version < d.Pedida || otro.Version.Major != d.Pedida.Major))
				motivos.Add(new Motivo(TipoMotivo.VersionDistinta, d.Mod, d.Pedida, otro.Version));
		}
		if (dlls.TryGetValue(mod, out var dll))
			foreach (var (otro, piezas) in PiezasAusentes(dll, dlls))
				motivos.Add(new Motivo(TipoMotivo.PiezasAusentes, otro, null,
					r.Archivos.GetValueOrDefault(otro)?.Version, piezas.ToList()));
		return motivos;
	}

	/// <summary>Lo que este código usa de otros y ya no existe en la versión instalada.</summary>
	private static SortedDictionary<string, SortedSet<string>> PiezasAusentes(Ensamblado dll, Dictionary<string, Ensamblado> dlls)
	{
		var faltan = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
		var clases = new HashSet<(string, string)>();
		void Anotar(string otro, string pieza)
		{
			if (!faltan.TryGetValue(otro, out var s))
				faltan[otro] = s = new(StringComparer.Ordinal);
			s.Add(pieza);
		}
		foreach (var t in dll.Modulo.GetTypeReferences()) {
			string ens = dll.Dueno(t);
			if (ens != dll.Nombre && dlls.TryGetValue(ens, out var otro)
				&& !otro.Tipos.ContainsKey(t.FullName) && !otro.Exportados.Contains(t.FullName)) {
				clases.Add((ens, t.FullName));
				Anotar(ens, t.FullName);
			}
		}
		foreach (var m in dll.Modulo.GetMemberReferences()) {
			if (m.DeclaringType is null or ArrayType or GenericParameter)
				continue;
			var clase = m.DeclaringType.GetElementType();
			string ens = dll.Dueno(clase);
			if (dlls.ContainsKey(ens) && !clases.Contains((ens, clase.FullName))
				&& !Existe(dlls, ens, clase.FullName, Ensamblado.Firma(m)))
				Anotar(ens, $"{clase.FullName}.{m.Name}");
		}
		return faltan;
	}

	/// <summary>Busca en la clase y en las que hereda. Ante la duda, dice que sí.</summary>
	private static bool Existe(Dictionary<string, Ensamblado> dlls, string ens, string clase, string firma)
	{
		while (true) {
			if (!dlls.TryGetValue(ens, out var dll))
				return clase != "System.Object";
			if (!dll.Tipos.TryGetValue(clase, out var t))
				return true; // se avisa aparte como clase ausente
			if (dll.Miembros(clase).Contains(firma))
				return true;
			if (t.BaseType == null)
				return false;
			var b = t.BaseType.GetElementType();
			ens = dll.Dueno(b);
			clase = b.FullName;
		}
	}

	// --- Coincidencias ----------------------------------------------------

	private static List<Elemento> Juntar(Revision r, Func<Huella, Dictionary<Clave, HashSet<Aspecto>>> parte)
	{
		var todo = new Dictionary<Clave, Elemento>();
		foreach (var (mod, huella) in r.Huellas)
			foreach (var (clave, aspectos) in parte(huella))
				if (clave.Mod != mod) // un mod ajustando su propio contenido no interesa
					Sumar(todo, clave, aspectos, new[] { mod });
		return todo.Values.ToList();
	}

	private static void Sumar(Dictionary<Clave, Elemento> todo, Clave clave, IEnumerable<Aspecto> aspectos, IEnumerable<string> mods)
	{
		if (!todo.TryGetValue(clave, out var e))
			todo[clave] = e = new Elemento(clave, new());
		foreach (var a in aspectos) {
			if (!e.Aspectos.TryGetValue(a, out var s))
				e.Aspectos[a] = s = new(StringComparer.OrdinalIgnoreCase);
			s.UnionWith(mods);
		}
	}

	private static void AgruparJefes(Revision r)
	{
		var porId = r.Npcs.Where(n => n.Clave.Mod == null).ToDictionary(n => n.Clave.Id);
		var jefes = new Dictionary<Clave, Elemento>();
		foreach (var (jefe, partes) in Jefes)
			foreach (int id in partes.Prepend(jefe))
				if (porId.TryGetValue(id, out var n))
					foreach (var (aspecto, mods) in n.Aspectos)
						Sumar(jefes, new Clave(jefe), new[] { aspecto }, mods);
		r.Jefes = Jefes.Where(j => jefes.ContainsKey(new Clave(j.jefe))).Select(j => jefes[new Clave(j.jefe)]).ToList();

		var porNombre = new SortedDictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
		foreach (var (mod, h) in r.Huellas) {
			var propios = h.JefesNuevos.Select(j => Regex.Replace(j.Split('/')[^1], @"(Head|Body|Tail|Hitbox)\d*$", ""))
				.Where(j => j.Length > 0).Distinct().ToList();
			if (propios.Count > 0)
				r.JefesNuevos.Add((mod, propios));
			foreach (string j in propios) {
				if (!porNombre.TryGetValue(j, out var s))
					porNombre[j] = s = new(StringComparer.OrdinalIgnoreCase);
				s.Add(mod);
			}
		}
		r.JefesNuevos = r.JefesNuevos.OrderByDescending(x => x.jefes.Count).ToList();
		r.JefesRepetidos = porNombre.Where(x => x.Value.Count > 1).Select(x => (x.Key, x.Value.ToList())).ToList();
	}
}
