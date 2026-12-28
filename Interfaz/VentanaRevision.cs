using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using RevisorMods.Motor;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.UI.Elements;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.UI;
using Terraria.UI;

namespace RevisorMods.Interfaz;

public enum ModoVentana { DesdeMenu, AntesDeRecargar, EnPartida }

public class VentanaRevision : UIState, IHaveBackButtonCommand
{
	private enum Pestana { Fallos, Mundos, Jefes, Npcs, Objetos }

	private const int MaximoFilas = 120;
	private static readonly Color Rojo = new(255, 130, 115), Ambar = new(255, 205, 95), Verde = new(140, 225, 150),
		Suave = new(185, 195, 220);

	private readonly ModoVentana modo;
	private readonly Dictionary<Pestana, UITextPanel<string>> pestanas = new();
	private UIPanel panel;
	private UIElement buscador, botones;
	private UISearchBar texto;
	private UITextPanel<string> filtro;
	private UIText estado;
	private UIList lista;
	private Task<Revision> tarea;
	private Revision revision;
	private Pestana actual = Pestana.Fallos;
	private string busqueda = "";
	private bool soloCoincidencias = true, pulsadoBuscador, buscarPendiente;

	public UIState PreviousUIState { get; set; }

	public VentanaRevision(ModoVentana modo) => this.modo = modo;

	private static string T(string clave, params object[] datos) => RevisorMods.Texto(clave, datos);

	// --- Construcción --------------------------------------------------------

	public override void OnInitialize()
	{
		var marco = new UIElement { HAlign = 0.5f, Top = { Pixels = 110 } };
		marco.Width.Set(0, 0.85f);
		marco.MaxWidth.Set(960, 0);
		marco.Height.Set(-150, 1);
		Append(marco);

		panel = new UIPanel { BackgroundColor = UICommon.MainPanelBackground };
		panel.Width.Set(0, 1);
		panel.Height.Set(-55, 1);
		marco.Append(panel);

		marco.Append(new UITextPanel<string>(T("Titulo"), 0.6f, true) {
			HAlign = 0.5f, Top = { Pixels = -38 }, BackgroundColor = UICommon.DefaultUIBlue,
		});

		int i = 0;
		foreach (var p in Enum.GetValues<Pestana>()) {
			var b = Boton(T("Pestana" + p), () => Mostrar(p));
			b.Left.Set(0, 0.2f * i++);
			b.Width.Set(-6, 0.2f);
			b.Top.Set(18, 0);
			b.OnUpdate += _ => b.BorderColor = p == actual ? Ambar : Color.Black;
			pestanas[p] = b;
			panel.Append(b);
		}

		estado = new UIText("", 0.9f) { Top = { Pixels = 66 }, IsWrapped = true, TextOriginX = 0 };
		estado.Width.Set(0, 1);
		panel.Append(estado);

		buscador = new UIElement { Top = { Pixels = 64 } };
		buscador.Width.Set(0, 1);
		buscador.Height.Set(36, 0);
		var caja = new UIPanel { BackgroundColor = new Color(25, 32, 62) };
		caja.Width.Set(-8, 0.55f);
		caja.Height.Set(34, 0);
		caja.SetPadding(4);
		texto = new UISearchBar(Language.GetText("Mods.RevisorMods.Ventana.Buscar"), 0.9f) { IgnoresMouseInteraction = true };
		texto.Width.Set(0, 1);
		texto.Height.Set(0, 1);
		texto.SetContents(null, true);
		texto.OnContentsChanged += s => {
			// Terraria lee el teclado mientras dibuja: cambiar aquí la lista cerraría el juego.
			busqueda = Plano(s ?? "");
			buscarPendiente = true;
		};
		caja.OnLeftClick += (_, _) => {
			pulsadoBuscador = true;
			texto.ToggleTakingText();
		};
		caja.Append(texto);
		buscador.Append(caja);
		filtro = Boton("", () => {
			soloCoincidencias = !soloCoincidencias;
			Rellenar();
		});
		filtro.Left.Set(0, 0.55f);
		filtro.Width.Set(0, 0.45f);
		buscador.Append(filtro);

		lista = new UIList { ListPadding = 6, ManualSortMethod = _ => { } };
		lista.Width.Set(-26, 1);
		panel.Append(lista);
		var barra = new UIScrollbar { HAlign = 1, Top = { Pixels = 112 } };
		barra.Height.Set(-118, 1);
		barra.SetView(100, 1000);
		lista.SetScrollbar(barra);
		panel.Append(barra);

		botones = new UIElement { VAlign = 1 };
		botones.Width.Set(0, 1);
		botones.Height.Set(45, 0);
		marco.Append(botones);

		Empezar(false);
	}

	private static UITextPanel<string> Boton(string texto, Action accion)
	{
		var b = new UITextPanel<string>(texto, 0.85f);
		b.Height.Set(34, 0);
		b.PaddingTop = b.PaddingBottom = 8;
		b.PaddingLeft = b.PaddingRight = 4;
		b.WithFadedMouseOver();
		b.OnLeftClick += (_, _) => {
			Terraria.Audio.SoundEngine.PlaySound(Terraria.ID.SoundID.MenuTick);
			accion();
		};
		return b;
	}

	private void Empezar(bool deNuevo)
	{
		revision = null;
		tarea = Puente.Revisar(deNuevo);
		Mostrar(Pestana.Fallos);
	}

	private void PonerBotones()
	{
		botones.RemoveAllChildren();
		var acciones = new List<(string, Action, Color?)>();
		if (modo == ModoVentana.EnPartida)
			acciones.Add((T("Cerrar"), HandleBackButtonUsage, null));
		else
			acciones.Add((T("Volver"), HandleBackButtonUsage, null));
		bool terminada = tarea.IsCompleted;
		if (terminada && modo != ModoVentana.AntesDeRecargar)
			acciones.Add((T("Repetir"), () => Empezar(true), null));
		if (revision?.Fallos.Count > 0 && modo != ModoVentana.EnPartida)
			acciones.Add((T("Desactivar", revision.Fallos.Count), DesactivarFallos, Ambar));
		if (terminada && modo == ModoVentana.AntesDeRecargar)
			acciones.Add(revision?.Fallos.Count == 0 ? (T("Recargar"), Puente.Recargar, Verde)
				: (T("RecargarIgual"), Puente.Recargar, Rojo));
		for (int i = 0; i < acciones.Count; i++) {
			var (nombre, accion, color) = acciones[i];
			var b = Boton(nombre, accion);
			b.Left.Set(3, (float)i / acciones.Count);
			b.Width.Set(-6, 1f / acciones.Count);
			b.Top.Set(8, 0);
			if (color is Color c)
				b.TextColor = c;
			botones.Append(b);
		}
	}

	private void DesactivarFallos()
	{
		if (Puente.Desactivar(revision.Fallos.Select(f => f.Mod).Where(m => m != nameof(RevisorMods))))
			Empezar(false); // se revisa otra vez, por si otro mod dependía de ellos
	}

	public void HandleBackButtonUsage()
	{
		if (modo == ModoVentana.EnPartida)
			IngameFancyUI.Close();
		else
			Puente.VolverAlMenu();
	}

	// --- Funcionamiento ------------------------------------------------------

	public override void Update(GameTime gameTime)
	{
		if (revision == null && tarea.IsCompletedSuccessfully) {
			revision = tarea.Result;
			bool seguir = modo == ModoVentana.AntesDeRecargar && revision.Fallos.Count == 0
				&& ModContent.GetInstance<ConfigRevisor>().SoloSiHayFallos;
			if (seguir) {
				Puente.Recargar();
				return;
			}
			Mostrar(actual);
		}
		else if (tarea.IsFaulted && estado.TextColor != Rojo) {
			Puente.Registrar(tarea.Exception);
			estado.SetText(T("Error"));
			estado.TextColor = Rojo;
			PonerBotones();
		}
		if (buscarPendiente) {
			buscarPendiente = false;
			Rellenar();
		}
		base.Update(gameTime);
	}

	public override void LeftClick(UIMouseEvent evt)
	{
		base.LeftClick(evt);
		// Pulsar fuera del buscador deja de escribir en él.
		if (!pulsadoBuscador && texto.IsWritingText)
			texto.ToggleTakingText();
		pulsadoBuscador = false;
	}

	private void Mostrar(Pestana p)
	{
		actual = p;
		foreach (var (q, b) in pestanas) {
			int n = revision == null ? 0 : q switch {
				Pestana.Fallos => revision.Fallos.Count,
				Pestana.Npcs => revision.Npcs.Count(x => x.Coincide),
				Pestana.Objetos => revision.Objetos.Count(x => x.Coincide),
				_ => 0,
			};
			b.SetText(n > 0 ? $"{T("Pestana" + q)} ({n})" : T("Pestana" + q));
			b.TextColor = q == p ? Ambar : Color.White;
			b.Height.Set(34, 0);
			b.Width.Set(-6, 0.2f);
		}
		PonerBotones();
		Rellenar();
	}

	private void Rellenar()
	{
		if (lista == null)
			return;
		bool conBuscador = actual is Pestana.Npcs or Pestana.Objetos && revision != null;
		if (texto.IsWritingText && !conBuscador)
			texto.ToggleTakingText();
		buscador.Remove();
		estado.Remove();
		if (conBuscador) {
			filtro.SetText(T(soloCoincidencias ? "SoloCoincidencias" : "VerTodo"));
			filtro.Width.Set(0, 0.45f);
			filtro.Height.Set(34, 0);
			panel.Append(buscador);
		}
		else {
			panel.Append(estado);
		}
		lista.Top.Set(112, 0);
		lista.Height.Set(-116, 1);
		lista.Clear();
		lista.ViewPosition = 0;

		if (revision == null) {
			estado.SetText(T("Revisando"));
			estado.TextColor = Color.White;
		}
		else {
			switch (actual) {
				case Pestana.Fallos: PonerFallos(); break;
				case Pestana.Mundos: PonerMundos(); break;
				case Pestana.Jefes: PonerJefes(); break;
				case Pestana.Npcs: PonerElementos(revision.Npcs, true); break;
				case Pestana.Objetos: PonerElementos(revision.Objetos, false); break;
			}
		}
		Recalculate();
	}

	// --- Contenido de cada pestaña ---------------------------------------------

	private string Nombres(IEnumerable<string> mods) => string.Join(", ", mods.Select(revision.Visible));

	private void PonerFallos()
	{
		int n = revision.Fallos.Count;
		estado.SetText(n == 0 ? T("SinFallos", revision.Mods.Count) : T("ConFallos", n, revision.Mods.Count));
		estado.TextColor = n == 0 ? Verde : Rojo;
		foreach (var f in revision.Fallos) {
			var fila = new Fila().Con(revision.Visible(f.Mod), Rojo, 1f);
			foreach (var m in f.Motivos) {
				string otro = m.Otro == null ? "" : m.Otro == "tModLoader" ? m.Otro : revision.Visible(m.Otro);
				fila.Con(T("Motivo" + m.Tipo, otro, m.Pedida, m.Hay, m.Piezas?.Count), Color.White);
				if (m.Piezas != null) {
					fila.Con(string.Join("\n", m.Piezas.Take(4)), Suave, 0.75f);
					if (m.Piezas.Count > 4)
						fila.Con(T("YMas", m.Piezas.Count - 4), Suave, 0.75f);
				}
			}
			if (f.Archivo != null)
				fila.Con(T("HechoPara", f.Archivo.Version, f.Archivo.Tml), Suave, 0.8f);
			lista.Add(fila);
		}
		lista.Add(new Fila().Con(T("LimiteFallos"), Suave, 0.8f));
	}

	private void PonerMundos()
	{
		estado.SetText(T("ConsejoMundos"));
		estado.TextColor = Ambar;
		var crea = revision.Huellas.Where(h => h.Value.CreaMundo).Select(h => h.Key).ToList();
		var duro = revision.Huellas.Where(h => h.Value.CambiaHardmode).Select(h => h.Key).ToList();
		if (crea.Count > 0)
			lista.Add(new Fila().Con(T("CreaMundo", crea.Count), Ambar).Con(Nombres(crea), Color.White).Con(T("CreaMundoNota"), Suave, 0.8f));
		if (duro.Count > 0)
			lista.Add(new Fila().Con(T("CambiaHardmode", duro.Count), Ambar).Con(Nombres(duro), Color.White));
		var bloques = revision.Huellas
			.Select(h => (h.Key, n: h.Value.Contenido.GetValueOrDefault("ModTile") + h.Value.Contenido.GetValueOrDefault("ModWall"),
				objetos: h.Value.Contenido.GetValueOrDefault("ModItem")))
			.Where(x => x.n > 0).OrderByDescending(x => x.n).ToList();
		if (bloques.Count > 0)
			lista.Add(new Fila().Con(T("Bloques", bloques.Count), Ambar).Con(T("BloquesNota"), Suave, 0.8f)
				.Con(string.Join("\n", bloques.Select(x => T("BloquesFila", revision.Visible(x.Key), x.n, x.objetos))), Color.White, 0.85f));
	}

	private void PonerJefes()
	{
		estado.SetText(T("ConsejoJefes"));
		estado.TextColor = Color.White;
		foreach (var (nombre, mods) in revision.JefesRepetidos)
			lista.Add(new Fila().Con(T("JefeRepetido", Revision.Separar(nombre), mods.Count), Ambar)
				.Con(Nombres(mods), Color.White).Con(T("JefeRepetidoNota"), Suave, 0.8f));
		foreach (var j in revision.Jefes) {
			var fila = new Fila().Con(j.Clave.Id switch {
				125 => T("Gemelos"),
				398 => T("SenorLuna"),
				_ => Lang.GetNPCNameValue(j.Clave.Id),
			}, Color.White, 1f);
			PonerAspectos(fila, j);
			lista.Add(fila);
		}
		foreach (var (mod, jefes) in revision.JefesNuevos)
			lista.Add(new Fila().Con(T("JefesNuevos", revision.Visible(mod), jefes.Count), Verde)
				.Con(string.Join(", ", jefes.Select(Revision.Separar)), Suave, 0.85f));
	}

	private void PonerElementos(List<Elemento> todos, bool npcs)
	{
		var filas = todos.Where(e => !soloCoincidencias || e.Coincide)
			.Select(e => (e, nombre: Nombre(e.Clave, npcs)))
			.Where(x => busqueda.Length == 0 || Plano(x.nombre).Contains(busqueda)
				|| x.e.Aspectos.Values.Any(m => m.Any(n => Plano(revision.Visible(n)).Contains(busqueda))))
			.OrderBy(x => !x.e.Coincide).ThenBy(x => x.nombre, StringComparer.CurrentCultureIgnoreCase).ToList();
		// Terraria tiene, por ejemplo, dos «Abeja»: con el número se sabe cuál es cada una.
		var repetidos = filas.Where(x => x.e.Clave.Mod == null).GroupBy(x => x.nombre).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
		foreach (var (e, nombre) in filas.Take(MaximoFilas)) {
			string titulo = e.Clave.Mod != null ? $"{nombre} ({revision.Visible(e.Clave.Mod)})"
				: repetidos.Contains(nombre) ? $"{nombre} (n.º {e.Clave.Id})" : nombre;
			var fila = new Fila().Con(titulo, Color.White, 1f);
			PonerAspectos(fila, e);
			lista.Add(fila);
		}
		if (filas.Count == 0)
			lista.Add(new Fila().Con(T("SinResultados"), Suave));
		else if (filas.Count > MaximoFilas)
			lista.Add(new Fila().Con(T("HayMas", MaximoFilas, filas.Count), Ambar));
		lista.Add(new Fila().Con(T("CoincidirNoEsError"), Suave, 0.8f));
	}

	private void PonerAspectos(Fila fila, Elemento e)
	{
		foreach (var (a, mods) in e.Aspectos.OrderBy(x => !e.SePisa(x.Key))) {
			string linea = $"{T("Aspecto" + a)}: {Nombres(mods)}";
			if (e.SePisa(a) && mods.Count == 2 && revision.SeConocen(mods.Min, mods.Max))
				linea += " " + T("SeConocen");
			fila.Con(linea, e.SePisa(a) ? Ambar : Suave, 0.85f);
		}
	}

	private static string Nombre(Clave c, bool npc)
	{
		if (c.Mod != null)
			return Revision.Separar(c.Nombre);
		string s = npc ? Lang.GetNPCNameValue(c.Id) : Lang.GetItemNameValue(c.Id);
		return string.IsNullOrWhiteSpace(s) ? T("Numero", c.Id) : s;
	}

	/// <summary>Para buscar sin fijarse en mayúsculas ni tildes.</summary>
	private static string Plano(string s) => string.Concat(s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD)
		.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
}

/// <summary>Una tarjeta con varios textos que se ajustan al ancho y calculan su altura.</summary>
public class Fila : UIPanel
{
	private readonly List<(string texto, Color color, float escala)> partes = new();
	private readonly List<(string texto, Color color, float escala, float y)> lineas = new();
	private float anchoPrevio = -1;

	public Fila()
	{
		Width.Set(0, 1);
		SetPadding(10);
		BackgroundColor = new Color(33, 43, 79) * 0.8f;
		BorderColor = new Color(60, 75, 125);
	}

	public Fila Con(string texto, Color color, float escala = 0.9f)
	{
		partes.Add((texto, color, escala));
		return this;
	}

	public override void Recalculate()
	{
		base.Recalculate();
		float ancho = GetInnerDimensions().Width;
		if (ancho < 20 || Math.Abs(ancho - anchoPrevio) < 0.5f)
			return;
		anchoPrevio = ancho;
		lineas.Clear();
		float y = 0;
		var fuente = FontAssets.MouseText.Value;
		foreach (var (texto, color, escala) in partes) {
			foreach (string linea in fuente.CreateWrappedText(texto, ancho / escala).Split('\n')) {
				lineas.Add((linea, color, escala, y));
				y += 26 * escala;
			}
			y += 3;
		}
		Height.Set(y + PaddingTop + PaddingBottom, 0);
		base.Recalculate();
	}

	protected override void DrawSelf(SpriteBatch spriteBatch)
	{
		base.DrawSelf(spriteBatch);
		var d = GetInnerDimensions();
		foreach (var (texto, color, escala, y) in lineas)
			Utils.DrawBorderString(spriteBatch, texto, new Vector2(d.X, d.Y + y), color, escala);
	}
}
