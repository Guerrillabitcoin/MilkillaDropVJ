# Milkilla Drop VJ

Panel de VJ para Windows, de código abierto, para tocar presets MilkDrop (`.milk`) en directo como si fuera un instrumento. Usa **BeatDrop** como motor, en dos decks, y saca la mezcla por **Spout**. Todo en español.

## Qué hace

- **Dos decks** con crossfade y seis formas de fundirlos (normal, recortes, diferencia, contornos, desplazar), mezcladas en la gráfica.
- **Reloj musical**: escucha lo que suena en el PC y saca BPM, compás, frase, pausas y drops.
- **Barras en vivo**: color, geometría, efectos, sensibilidad, textura, movimiento y ambiente, por deck o para los dos.
- **PLAY como instrumento**: tocarlo a ritmo hace crecer un efecto, distinto según la música; mantenerlo convierte las barras en un piano.
- **Automático** que sigue los cambios de la música: empieza flojito y solo cambia de visual si el cambio se confirma.
- **Aprende de ti**: «me gusta», «no me gusta», parejas y frases guardadas pesan en lo que elige.
- **Mando MIDI** de 8×8 pads con tiras táctiles, o cualquier otro asignando los controles a mano.

## Montarlo desde cero

Necesitas Windows 10 u 11 de 64 bits y una tarjeta gráfica con Direct3D 11.

### 1. Carpetas

En el Escritorio:

```
milkilla\
├─ MilkillaDropVJ-bars\          este repositorio
├─ BeatDrop\BeatDrop Music Visualizer v1.5\
│  ├─ BeatDrop_x64.exe
│  └─ BeatDrop_x64_MilkillaRates.exe     el motor modificado (paso 2)
├─ MilkDrop 3.31\
│  └─ Plugins\Milkdrop2\Presets\          tus .milk, en las subcarpetas que quieras
└─ Milkilla-Suite.bat            puede estar vacío: si existe, sesiones, frases y registros se guardan aquí;
                                 si no, en %APPDATA%\MilkillaDropVJ
```

El repositorio no incluye presets. El automático y las parejas solo usan archivos cuyo nombre empieza por `Guerrilla`, con el formato `Guerrilla Pack - Nombre.milk`. Para usar otro prefijo, cambia `IsOwn` y `Bare` en `Services/PackSheets.cs`.

### 2. El motor: BeatDrop modificado

El BeatDrop normal muestra los presets, pero no oye las barras ni los efectos. Hace falta esta versión:

1. Código: <https://github.com/Guerrillabitcoin/beatdrop-music-visualizer>, rama `claude/milkilla-centro`.
2. Se compila en GitHub Actions (flujo «Build»). Descarga el artefacto `BeatDrop-Release-windows-2022`. Caducan: si ya no está, lanza el flujo en una copia tuya.
3. Copia su `BeatDrop_x64.exe` con el nombre `BeatDrop_x64_MilkillaRates.exe`, junto al original. El panel lo prefiere si existe.

Si tu BeatDrop está en otra carpeta, pon la ruta en `BeatDropPath`, en `%APPDATA%\MilkillaDropVJ\settings.json`.

### 3. Spout

Copia `Spout.dll` (x64) en `nativo\`, si al compilar sale el aviso de que falta. Es la del [Spout SDK oficial](https://github.com/leadedge/Spout2/releases), versión 2.7.17.

### 4. Compilar y abrir

Instala el [SDK de .NET 8](https://dotnet.microsoft.com/download/dotnet/8.0) y, en la carpeta del repositorio:

```
dotnet build MilkillaDropVJ.csproj -c Release
bin\Release\net8.0-windows\MilkillaDropVJ.exe
```

El panel abre los dos decks él solo. Para proyectar, usa la ventana de salida «Milkilla» o recibe el Spout `Milkilla` en otro programa.

### 5. El mando (opcional)

Conéctalo en modo MIDI y elígelo en la pestaña **MIDI** la primera vez; después se abre solo. Ver [docs/MANDO.md](docs/MANDO.md).

## Qué toca la red

Nada sale a internet. El panel abre una puerta en `127.0.0.1:8791`, solo para programas de ese mismo PC.

## Documentos

- [docs/MANDO.md](docs/MANDO.md): qué hace cada botón y qué mensajes MIDI espera.
- [docs/RELOJ-Y-SESIONES.md](docs/RELOJ-Y-SESIONES.md): el reloj musical y lo que se apunta en cada sesión.
- [docs/CANALES-BEATDROP.md](docs/CANALES-BEATDROP.md): cómo habla el panel con el motor.

## Comprobar

`dotnet run --project SmokeClock -c Release` prueba el reloj con música sintética y debe acabar en `RESULTADO: OK`. Los números de versión internos (`t100`, `t132`…) que salen en los comentarios dicen en qué entrega se hizo cada cosa.

## Código de otros

- [BeatDrop](https://github.com/OfficialIncubo/BeatDrop-Music-Visualizer) (BSD-3-Clause), basado en MilkDrop 2. Va aparte, como programa externo.
- Paquetes: `NAudio.Wasapi` y `Vortice.Windows` (MIT), y `Spout.NETCore` con Spout (BSD).
- Letra del logo: Monoton (SIL Open Font License, en `Assets/OFL.txt`).
