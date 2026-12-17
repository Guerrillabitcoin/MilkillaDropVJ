# Cómo habla el panel con BeatDrop

BeatDrop corre como dos programas aparte, uno por deck. El panel los abre con la variable `MILKILLA_DECK` (`1` o `2`) y les manda los valores por memoria compartida. El motor los lee en cada fotograma. Si el panel se cierra, los presets vuelven a verse como son.

| Canal | Deck 1 | Deck 2 | Tamaño |
|---|---|---|---|
| Velocidades | `Local\MilkillaBeatDropRates` | `Local\MilkillaBeatDropRates2` | 64 bytes |
| Efectos | `Local\MilkillaBeatDropFx` | `Local\MilkillaBeatDropFx2` | 256 bytes |

Los dos usan un contador de secuencia: impar mientras se escribe, par cuando los datos son completos. Así nunca se lee algo a medias.

## Velocidades

Seis multiplicadores en coma flotante desde el byte 16: animación, zoom, curva del zoom, rotación, warp y estirado. 1 = normal.

## Efectos

46 valores de 0 a 1. El orden y las posiciones exactas están en `Services/BeatDropFxChannel.cs` (lado panel) y en `vis_milk2/milkilla_fx.h` (lado motor). Si cambias uno, cambia el otro.

## Vídeo

Cada deck envía su imagen por Spout. El panel las recibe, las mezcla en la gráfica (`Services/GpuMixer.cs`) y publica el resultado como `Milkilla`.
