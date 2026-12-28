using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using RevisorMods.Interfaz;
using RevisorMods.Motor;
using Terraria;
using Terraria.GameContent.UI.Elements;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using Terraria.ModLoader.Core;
using Terraria.ModLoader.UI;
using Terraria.UI;

namespace RevisorMods;

public class RevisorMods : Mod
{
	internal static ModKeybind Tecla;

	public override void Load()
	{
		Tecla = KeybindLoader.RegisterKeybind(this, "AbrirRevision", "None");
		Puente.Conectar(this);
	}

	public override void Unload()
	{
		Puente.Desconectar();
		Tecla = null;
	}

	internal static string Texto(string clave, params object[] datos) =>
		Language.GetTextValue($"Mods.RevisorMods.Ventana.{clave}", datos);
}

public class ConfigRevisor : ModConfig
{
	public override ConfigScope Mode => ConfigScope.ClientSide;

	[DefaultValue(true)]
	public bool RevisarAlRecargar;

	[DefaultValue(false)]
	public bool SoloSiHayFallos;
}

/// <summary>
/// Une este mod con el menú de tModLoader. El menú es una parte interna del juego y puede
/// cambiar: si algo no se encuentra, se avisa en el registro y el resto sigue funcionando.
/// </summary>
internal static class Puente
{
	private const BindingFlags Todo = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
	private const int MenuMods = 10000, MenuPropio = 888;

	private static Mod mod;
	private static Type cargador, organizador;
	private static UIElement boton;
	private static Action recargarOriginal;
	private static string listaAprobada;
	private static bool permitir;
	private static (string lista, Task<Revision> tarea) ultima;

	internal static void Conectar(Mod m)
	{
		mod = m;
		var juego = typeof(Main).Assembly;
		cargador = typeof(ModLoader);
		organizador = juego.GetType("Terraria.ModLoader.Core.ModOrganizer");
		listaAprobada = Lista();

		if (cargador.GetMethod("Reload", Todo, Type.EmptyTypes) is MethodInfo recargar)
			MonoModHooks.Add(recargar, AlRecargar);
		else
			mod.Logger.Warn("No se encontró ModLoader.Reload: no se revisará antes de recargar.");

		var menu = juego.GetType("Terraria.ModLoader.UI.UIMods");
		if (menu?.GetMethod("OnActivate", Todo, Type.EmptyTypes) is MethodInfo abrir && menu.GetField("uIElement", Todo) != null)
			MonoModHooks.Add(abrir, AlAbrirMenu);
		else
			mod.Logger.Warn("No se encontró el menú de mods: usa la tecla o /revisar dentro de un mundo.");
	}

	internal static void Desconectar()
	{
		var b = boton;
		Main.QueueMainThreadAction(() => b?.Remove());
		boton = null;
		recargarOriginal = null;
		ultima = default;
		mod = null;
	}

	// --- Enganches ---------------------------------------------------------

	private static void AlRecargar(Action original)
	{
		var config = ModContent.GetInstance<ConfigRevisor>();
		if (permitir || config is not { RevisarAlRecargar: true } || Lista() == listaAprobada) {
			permitir = false;
			original();
			return;
		}
		recargarOriginal = original;
		Abrir(ModoVentana.AntesDeRecargar);
	}

	private static void AlAbrirMenu(Action<object> original, object menu)
	{
		original(menu);
		if (boton?.Parent != null || menu.GetType().GetField("uIElement", Todo)?.GetValue(menu) is not UIElement panel)
			return;
		boton = new UITextPanel<string>(RevisorMods.Texto("Boton"), 0.8f) {
			HAlign = 1f,
			Top = { Pixels = -32 },
			BackgroundColor = UICommon.DefaultUIBlue,
		}.WithFadedMouseOver();
		boton.OnLeftClick += (_, _) => Abrir(ModoVentana.DesdeMenu);
		panel.Append(boton);
	}

	// --- Acciones de la ventana --------------------------------------------

	internal static void Abrir(ModoVentana modo)
	{
		var ventana = new VentanaRevision(modo);
		if (modo == ModoVentana.EnPartida) {
			IngameFancyUI.OpenUIState(ventana);
			return;
		}
		Main.MenuUI.SetState(ventana);
		Main.menuMode = MenuPropio;
	}

	internal static void VolverAlMenu() => Main.menuMode = MenuMods;

	internal static void Recargar()
	{
		if (recargarOriginal == null) {
			VolverAlMenu();
			return;
		}
		permitir = true;
		listaAprobada = Lista();
		cargador.GetMethod("Reload", Todo, Type.EmptyTypes).Invoke(null, null);
	}

	/// <summary>Igual que pulsar el interruptor de cada mod en el menú: se puede deshacer.</summary>
	internal static bool Desactivar(IEnumerable<string> mods)
	{
		if (cargador.GetMethod("SetModEnabled", Todo, new[] { typeof(string), typeof(bool) }) is not MethodInfo m)
			return false;
		foreach (string nombre in mods)
			m.Invoke(null, new object[] { nombre, false });
		return true;
	}

	// --- Datos ---------------------------------------------------------------

	private static HashSet<string> Activos() =>
		cargador.GetProperty("EnabledMods", Todo)?.GetValue(null) as HashSet<string>
		?? ModLoader.Mods.Select(m => m.Name).Where(n => n != "ModLoader").ToHashSet();

	private static string Lista() => string.Join("|", Activos().OrderBy(m => m, StringComparer.Ordinal));

	/// <summary>Los mods que tModLoader cargaría: él los busca, elige la versión y los lee.</summary>
	private static Dictionary<string, ArchivoTmod> Instalados()
	{
		var salida = new Dictionary<string, ArchivoTmod>();
		foreach (object local in (Array)organizador.GetMethod("FindMods", Todo).Invoke(null, new object[] { false })) {
			var archivo = (TmodFile)local.GetType().GetField("modFile", Todo).GetValue(local);
			salida[archivo.Name] = new ArchivoTmod(archivo);
		}
		return salida;
	}

	/// <summary>Revisa en segundo plano. Reutiliza el resultado si la lista no ha cambiado.</summary>
	internal static Task<Revision> Revisar(bool deNuevo = false)
	{
		string lista = Lista();
		if (!deNuevo && ultima.lista == lista && ultima.tarea is { IsFaulted: false })
			return ultima.tarea;
		var entorno = new Entorno(Instalados(), Activos().ToList());
		ultima = (lista, Task.Run(() => Revisor.Revisar(entorno)));
		return ultima.tarea;
	}

	internal static void Registrar(Exception e) => mod?.Logger.Error("La revisión no pudo terminar", e);
}

public class JugadorRevisor : ModPlayer
{
	public override void ProcessTriggers(TriggersSet triggersSet)
	{
		if (RevisorMods.Tecla?.JustPressed == true)
			Puente.Abrir(ModoVentana.EnPartida);
	}
}

public class ComandoRevisar : ModCommand
{
	public override string Command => "revisar";
	public override CommandType Type => CommandType.Chat;
	public override string Description => RevisorMods.Texto("Comando");
	public override void Action(CommandCaller caller, string input, string[] args) =>
		Main.QueueMainThreadAction(() => Puente.Abrir(ModoVentana.EnPartida));
}

public class ComandoModcheck : ComandoRevisar
{
	public override string Command => "modcheck";
}
