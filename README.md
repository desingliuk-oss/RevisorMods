# Revisor de mods / Mod Checker

Mod para tModLoader que revisa tus mods **antes de cargarlos**. Autor: Liu.

## Qué hace

- Predice qué mods fallarían al cargar y explica por qué.
- Señala los mods que dejan más huella en tus mundos.
- Muestra qué jefes, NPC y objetos tocan varios mods a la vez.
- Funciona en español e inglés, según el idioma del juego.

Lee los mods con las funciones del propio tModLoader: no ejecuta su código, no modifica archivos y no envía datos por internet.

## Cómo abrirlo

- En el menú de mods, con **Revisar compatibilidad**.
- Dentro de un mundo, con `/revisar`, `/modcheck` o la tecla que elijas en Controles.
- Se abre solo al recargar si has cambiado la lista de mods. Se puede apagar en sus opciones.

## Capturas

Tomadas con 86 mods activos.

**Avisa antes de recargar si un mod va a fallar:**

![Fallos](capturas/1-fallos.jpg)

**Mods que dejan huella en los mundos:**

![Mundos](capturas/2-mundos.jpg)

**Jefes que tocan varios mods:**

![Jefes](capturas/3-jefes.jpg)

**Dentro del mundo, con `/revisar`:**

![NPC](capturas/4-npc.jpg)

## Límites

- Comprueba versiones y piezas que faltan. Un mod puede cargar bien y fallar durante la partida.
- Detecta que un mod toca algo, no cuánto lo cambia. Coincidir no es un error.
- No puede saber si un mundo se dañará. Haz copias.

## Compilar

Copia esta carpeta en `ModSources` con el nombre `RevisorMods` y usa **Compilar y recargar** en tModLoader. Hace falta el SDK de .NET 8.

| Carpeta | Contenido |
|---|---|
| `Motor` | Lee los mods y busca problemas. |
| `Interfaz` | La ventana. |
| `Localization` | Los textos en español e inglés. |

## Compatibilidad

Probado a la vez con 85 mods de otros autores, como Calamity, Thorium, Fargo's Souls e Infernum. La [lista completa con versiones](COMPATIBILIDAD.md) indica también qué falta por probar.

## Licencia

Puedes usarlo gratis, incluirlo en colecciones y aprender del código. No puedes volver a subirlo, venderlo ni presentarlo como tuyo. Si reutilizas una parte, da crédito a **Liu** y enlaza aquí. Los detalles están en [LICENSE.md](LICENSE.md).

## English

Checks your mods before they load, predicts load failures, and shows which bosses, NPCs and items are touched by several mods. Open it from the mods menu, with `/modcheck`, or with a key. It only reads mod files: it never runs their code or sends data online.

Free to use, but do not re-upload, sell or claim it as yours. Credit **Liu** if you reuse code. See [LICENSE.md](LICENSE.md).
