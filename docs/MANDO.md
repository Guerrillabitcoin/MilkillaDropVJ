# El mando

Pensado para un mando de 8×8 pads con ocho tiras táctiles, en modo MIDI. Cualquier otro vale asignando sus controles en la pestaña **MIDI** con **MIDI Learn**. El botón **Mapa mando** del panel enseña lo mismo que esta página, en vivo.

Todo va por el **canal 1**. Los botones mandan CC (valor 64 o más = pulsado), los pads notas y las tiras CC absolutos de 0 a 127.

## Pads (notas)

La fila de abajo son las notas 0–7 y la de arriba 56–63, de izquierda a derecha.

| Zona | Qué hace |
|---|---|
| Columnas A–D | Cargan el preset de esa casilla de la hoja. Con SHIFT, en el deck 2 |
| 4×4 de abajo a la derecha | Transiciones 1–16: entran despacio; otra vez, vuelven |
| 4×4 de arriba a la derecha | Luces y parejas guardadas |
| DUPLICATE + pad | Guarda ahí lo que suena. Mantener un pad: efecto solo mientras lo aprietas |

## Tiras (CC)

Cada hoja de barras usa ocho CC seguidos: A = 48–55, B = 56–63… hasta H = 104–111. Los botones de grupo A–H (CC 8–15) cambian de hoja y las flechas de página, de banco.

## Botones (CC)

| Botón | CC | Qué hace |
|---|---|---|
| PLAY | 43 | Me gusta. A ritmo: el efecto crece. Dos toques rápidos: distorsión. Mantener: piano con las tiras |
| REC | 46 | No me gusta. Tres o más seguidos: cambia de visual |
| MACRO / LEVEL | 26 / 27 | Me gusta / no me gusta, en firme |
| TEMPO | 42 | Marcar el tempo a mano |
| AUTO | 30 | Cuándo entran las cargas: ya, al beat, al compás o a la frase |
| SELECT, SWING, TUNE, LOCK, NOTES, PERFORM | 37, 36, 35, 34, 33, 32 | Forma de fundir los dos decks |
| CLEAR | 19 | Calma: frena los destellos. Con SHIFT, efectos a neutro |
| Cruceta | 21–24 | Mueve el cursor por la hoja |
| MUTE, SOLO | 114, 115 | Preparar la transición al otro deck / apagar despacio la hoja de barras |
| Flechas de página | 112, 113 | Banco de hojas 1 o 2 |
| NOTE REPEAT | 25 | Carga la casilla del cursor |

## Colores de los pads

El panel manda el color en la velocidad de la nota: `color × 4 + estado` (0 tenue, 1 tenue parpadeando, 2 brillante, 3 parpadeando). El mando tiene que aceptar que el PC controle sus luces. La paleta se edita en `%APPDATA%\MilkillaDropVJ\mando-led-palette.json`.

## Lectura por USB

Con un modelo concreto (`Services/MandoHidShiftWatcher.cs`, identificador USB `17CC:1500`) el panel lee también los botones por USB, solo lectura, porque SHIFT y los grupos no mandan MIDI. Con otros mandos no hace nada. Si otro programa usa el mando a la vez, apunta su nombre de proceso, uno por línea, en `%APPDATA%\MilkillaDropVJ\programas-del-mando.txt`, y el panel dejará de atender los pads por USB mientras esté abierto.
