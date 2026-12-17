# Reloj musical y sesiones (t100)

## Qué hace
El panel escucha lo que suena en el PC (la misma salida de audio que ve el visualizador) y calcula:

- **BPM** (de 85 a 185, con preferencia por la zona psytrance/techno) y la **fase** de cada beat.
- **Compases** (de 4 beats) y **frases** (8, 16 o 32 compases, a elegir en la cabecera).
- El **«1»** de la frase se fija solo cuando:
  - entra la música tras un silencio (su primer golpe es el 1), o
  - vuelve el bombo tras 2 compases o más sin él (el drop después de un breakdown).
  También se puede fijar a mano con el botón **1** (o un botón del mando) justo en el primer golpe de una frase.
- Durante un breakdown o build-up (sin bombo) el tempo se mantiene: no se deja engañar por redobles ni risers.

Prueba con audio sintético (`SmokeClock`): BPM exacto (±0,05), fase a ±1–4 ms,
drop detectado como «1», 0 bombos falsos en el breakdown, cambio de tempo 140→132 enganchado en <10 s.

## Cabecera del panel
`142.0 BPM · ●○○○ · compás 5/16 · frase 3 · [Tap] [1] [🔒] [Cargar ya ▾] [☐ Strobe a tempo] [1/4 ▾] [16 c. ▾] [☑ ● Grabar sesión]`

- BPM en gris = sin señal o poca confianza (entonces nada espera al reloj).
- El punto rosa es el 1 del compás (solo cuando el 1 está fijado; si no, «?» junto al compás).
- **Tap**: 4 golpes o más fijan el tempo (y lo mantienen ±4 % durante 30 s).
- **🔒**: bloquea el BPM; solo se corrige la fase.
- **Cargar**: *Cargar ya* (como siempre) · *Al beat* · *Al compás* · *A la frase*. La carga se manda
  `ClockAnticipateMs` (100 ms por defecto, en settings.json) antes del corte. Si mientras espera pides otro
  preset para ese deck, entra el último. Sin reloj fiable, carga al momento.
- **Strobe a tempo**: el strip Strobe (página D / H) pasa a ser la intensidad de un destello sincronizado
  (1/4, 1/8, 1/16, 1/2 o solo el 1). Necesita el BeatDrop modificado; con el normal no hay strobe. Ajuste fino del destello: `ClockOffsetMs` en settings.json (ms, + = antes).

## MIDI (pestaña MIDI → aprender)
Destinos nuevos, para asignar a botones libres del mando:
`Reloj: tap tempo` · `Reloj: «este es el 1»` · `Reloj: bloquear BPM` · `Reloj: cuantizar cargas` ·
`Reloj: strobe a tempo` · `Reloj: división del strobe` ·
`Marcar: DROP` · `Marcar: BREAKDOWN` · `Marcar: BUILD-UP`.

Las **marcas** son la parte más valiosa para el aprendizaje: le dicen al motor dónde estaban de verdad los
drops, breakdowns y build-ups. Con unas cuantas sesiones marcadas se puede entrenar y comprobar la fase 2.

## Sesiones (base de aprendizaje)
Con «● Grabar sesión» activo (por defecto) se crea `milkilla\sesiones\sesion-AAAAMMDD-HHMMSS.jsonl`:
una línea JSON por evento, solo números y nombres de preset (sin audio ni vídeo), unos pocos MB por hora.

| k | cuándo | campos |
|---|---|---|
| start | al abrir | presets en uso, ajustes del reloj |
| beat | cada beat | bpm, conf, b (0-3), bar, ph, kick, lo/mi/hi (dB), on (onsets), auto |
| load | cada carga | deck, preset, key, src, ok, posición en el compás |
| strip | barra movida (tras 250 ms quieta) | page, strip, label, v |
| page | cambio de página de strips | page, mode |
| mark | marca manual | what (drop/breakdown/buildup), posición |
| clock | tap, 1, lock, cuantizar, strobe… | what, v, src |
| fxreset / stop | CLEAR / al cerrar | |

## Archivos
- `Services\BeatClockAnalyzer.cs` — DSP puro (bandas, onsets, autocorrelación, PLL, compases).
- `Services\BeatClockService.cs` — captura loopback WASAPI (NAudio.Wasapi 2.2.1, MIT), reenganche y relleno de silencio.
- `Services\SessionRecorder.cs` — grabación JSONL en segundo plano.
- `MainWindow.Clock.cs` — cabecera, acciones, strobe a tempo (canal FX 18–21 + QPC), cuantización, grabación.
- `SmokeClock\` — prueba con audio sintético (`dotnet run -c Release`).
- Visualizador: `vis_milk2\milkilla_fx.h` (`SyncedFlash`).

Otros tipos de línea: `like` (voto), `song` (título que da Windows), `cambio` (cambio de música: sospecha, confirmado o descartado), `playfx` (efecto de PLAY) y `snap` (estado completo cada 30 s). La lista entera está al principio de `Services/SessionRecorder.cs`.

Las sesiones incluyen los títulos de lo que suena. Son tuyas: no las subas al repositorio.
