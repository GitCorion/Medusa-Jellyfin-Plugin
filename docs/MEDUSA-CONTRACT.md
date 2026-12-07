# Contrato con Medusa

Documento de referencia para cambiar el plugin sin romper la reproducción de
Medusa. No describe lo que el plugin hace hoy en abstracto: describe lo que
Medusa consume de verdad.

- Plugin: `Jellyfin.Plugin.Catalogo` 1.2.0.0 (contrato congelado desde 1.1.4.0).
- Medusa: `main` (`e1ad950`) y build `2.4.2-beta.6`.
- Jellyfin: 12.4.

La negociación por dispositivo descrita en §2 y §8 es **aditiva**: no cambia
`api_version=1`, no renombra campos y los clientes que no envían `device`
siguen recibiendo exactamente la misma respuesta que en 1.1.4.0.

## 1. Flujo real de Medusa

Medusa no pide `PlaybackInfo` en frío. El orden es:

1. `getItemDetail()` sobre el ítem de Jellyfin.
2. Detecta `.strm` con `JellyfinPlaybackSourceResolver.isStrm()`.
3. Elige la primera `MediaSource` (o la preferida) y saca `release` del
   `Path` del `.strm`.
4. `GET /Medusa/Capabilities`.
5. `GET /Medusa/Status/{itemId}?release=...`.
6. Si `stream_ready` es `false`, `POST /Medusa/Prepare/{itemId}?release=...`
   una sola vez.
7. Poll de `Status` cada 1,5 s hasta `stream_ready`.
8. Solo entonces pide `PlaybackInfo` y construye los candidatos de
   reproducción.
9. Durante la reproducción vuelve a consultar `Status` para vigilar
   `stream_generation`; si cambia, reinicia la reproducción.

Referencias:

- `app/src/main/java/tv/medusa/app/ui/screens/player/PlayerViewModel.kt`
- `app/src/main/java/tv/medusa/app/data/remote/jellyfin/MedusaModels.kt`
- `app/src/main/java/tv/medusa/app/data/remote/jellyfin/JellyfinPlaybackSourceResolver.kt`
- `docs/PLAYBACK.md`

## 2. Endpoints que Medusa consume

### `GET /Medusa/Capabilities`

Anónimo. Medusa lo considera soportado solo si:

```json
{
  "api_version": 1,
  "features": ["status", "prepare", "..."]
}
```

`MedusaCapabilitiesDto.isSupported` exige `api_version == 1` y que `features`
contenga `status` y `prepare`. **Añadir features es seguro; quitarlas,
renombrarlas o cambiar `api_version` rompe la detección.**

### `GET /Medusa/Status/{itemId}?release=&device=`

Autenticado. `device` es **opcional**: un JSON URL-encoded con capacidades del
dispositivo (ver §8). Devuelve:

```json
{
  "is_catalog": true,
  "item_id": "...",
  "key": "movie:tmdb:...",
  "release_id": 123,
  "status": { "...": "..." },
  "recommended_media_source_id": "...",
  "recommended_release_id": 123,
  "versions": [ { "...": "..." } ],
  "media_source_versions": [
    { "media_source_id": "...", "release_id": 123 }
  ]
}
```

`media_source_versions` es **aditivo y opcional para el cliente**: mapea cada
`MediaSource.Id` de Jellyfin con su `release_id`, aunque
`CatalogoMediaSourceManager.ApplyLocalPath` ya haya reescrito `Path` a un
fichero local (el plugin guarda el release antes de esa reescritura). Medusa
puede usar este mapa para enviar el `release` correcto aunque `Path` ya no
contenga `?release=`. El orden es el mismo que el de `MediaSources`; el plugin
no reordena las fuentes ni introduce cambios de `Path`/`Id` distintos del
`ApplyLocalPath` ya existente.

Medusa usa, entre otros:

- `is_catalog`
- `status.stream_ready`
- `status.stream_generation`
- `status.stream_switched_at`
- `status.stream_switch_reason`
- `status.release_id`
- `status.state`
- `status.progress`
- `status.buffer_bytes`
- `status.buffer_required`
- `status.downloaded_bytes`
- `status.size_bytes`
- `status.speed_bps`
- `status.eta_seconds`
- `status.seeds`
- `status.peers`

El plugin debe seguir pasando el `status` de TOD sin reescribir nombres ni
semántica.

### Cooldown, alternativas y selección manual

- Si el release consultado está en cooldown, TOD responde
  `state=UNAVAILABLE`, `playback_state=unavailable`,
  `reason=stream_bad_swarm`, `release_id=<pedido>` y `versions` con el
  campo `available` por versión. El plugin **no reescribe** ese estado y
  **no arranca automáticamente** otra versión: lo anuncia para que Medusa lo
  muestre.
- `recommended_release_id` y `recommended_media_source_id` señalan la mejor
  alternativa disponible para que la interfaz la ofrezca como sugerencia. Si
  TOD incluye `status.selection.matched_release_id`, ese valor manda y las
  heurísticas antiguas (`release` pedido, `recommended_release_id` de TOD,
  compatibilidad por nombre/resolución) se usan sólo cuando falta.
- `versions[].match_score` (número, opcional) y `status.selection`
  (`matched_release_id`, `reason`, `score_breakdown`; opcional) se reenvían sin
  modificar dentro de `status`; `match_score` también se expone en `versions`.
- Hay un `.strm` multiversión (sin `release`) y un `.strm` por versión
  (`&release=<id>`). Si el cliente pasa `release=` o abre un `.strm` de
  versión, esa elección se respeta. Sólo se considera inviable si TOD marca
  `UNAVAILABLE`/`ERROR`, `source=unavailable`, `stream_bad_swarm`,
  `release_not_found`, `tracker_blocked` o `release_id=null`.

Comportamientos especiales:

- `401`: Medusa reintenta autenticación.
- `503`: Medusa muestra `message` y distingue `UNAVAILABLE` si contiene
  «No hay ninguna fuente».
- `404` o error de red: Medusa sigue en modo *fail-open* como un ítem normal.
- `is_catalog: false`: Medusa reproduce como cualquier ítem de Jellyfin.

### `POST /Medusa/Prepare/{itemId}?release=&device=`

Autenticado. Medusa lo llama una sola vez tras ver `stream_ready=false`.
Espera éxito y luego sigue haciendo poll de `Status`. Un `503` con `message`
se muestra en el overlay. Acepta el mismo parámetro `device` opcional que
`Status`.

### `POST/DELETE /Medusa/Lease/{itemId}`

Lo usa el ecosistema del plugin para mantener el lease de TOD. Medusa no
depende de este endpoint para su flujo principal, pero no se debe cambiar su
semántica sin revisar `PlaybackLeaseService`.

### Alias legacy `/Catalogo/*`

Se mantiene para la app estable 2.4.1. No retirar mientras haya clientes
estables.

### Endpoints aditivos de 1.2.0.0

`GET /Medusa/Config`, `GET|PUT|DELETE /Medusa/Trakt/Credentials` y
`GET /Medusa/Tmdb/{**path}` son **aditivos**: `Capabilities` solo añade las
features `tmdb-proxy` y `trakt-sync` y el campo `tmdb_configured` (booleano,
sin la clave). No cambian `api_version=1`, ni las features `status`/`prepare`,
ni los DTO de `Status`/`Prepare`/`Lease`. Tampoco tocan
`CatalogoMediaSourceManager`, los filtros, los leases ni la negociación de
versiones: el flujo de reproducción de Medusa sigue siendo exactamente el
descrito arriba, con o sin credenciales Trakt o clave TMDB configuradas.

## 3. Invariantes que no se deben romper

1. **`api_version = 1`** y las features `status` y `prepare` siguen presentes.
2. **Forma y nombres** de `MedusaStatusDto`, `MedusaPrepareResponseDto` y
   `MedusaErrorDto`.
3. **`is_catalog`** sigue significando «este ítem es del catálogo TOD».
4. **`MediaSources`**: Medusa elige la primera fuente y saca `release` del
   `Path`. No reordenar, añadir variantes delante ni cambiar `Path`/`Id` sin
   una razón y una prueba explícita.
5. **`Path` del `.strm`** sigue terminando en `.strm` y conservando el query
   `key` y `release`.
6. **`Container`** puede pasar de `strm` a `mkv` en el fast-start; Medusa
   sigue detectando `.strm` por el `Path`. No eliminar el `Path`.
7. **`stream_ready`** sigue viniendo de TOD; no inventar un `true` antes de
   que TOD pueda servir bytes.
8. **`stream_generation`** no se debe filtrar ni normalizar: Medusa reinicia
   cuando cambia.
9. **`HideTextSubtitles`** e **`IsComplete`** son parches deliberados para que
   ffmpeg no se quede leyendo el torrent a medias. No tocarlos sin reproducir
   el caso de un `.strm` frío con subtítulos de texto.
10. **`GetPlaybackMediaSources`** no debe bloquearse varios segundos en el
    camino de Medusa. Medusa ya hace su propio overlay y poll.
11. **`device`, `selection`, `match_score` y `media_source_versions`** son
    opcionales y aditivos. Si no se envía `device`, TOD recibe sólo los
    parámetros legacy `max_width`/`supports_4k`/`supports_dv`, igual que en
    1.1.4.0. `api_version` sigue siendo `1`.

## 4. Matriz de riesgo

| Cambio propuesto | Toca | Riesgo para Medusa | Mitigación |
|---|---|---|---|
| Preparar en `PlaybackInfo` | `GetPlaybackMediaSources` | Medio: en el camino normal Medusa ya está `stream_ready`; en *fail-open* puede llegar frío y duplicar `Prepare`. | Flag apagado por defecto; detectar Medusa y no cambiar su camino. |
| Esperar buffer antes de responder `PlaybackInfo` | `GetPlaybackMediaSources` | Bajo/medio: Medusa solo lo pide tras `stream_ready`; en *fail-open* podría colgarse. | Solo modo nativo; timeout corto; nunca si el cliente es Medusa. |
| Fast-start con `allowMediaProbe=false` | `GetPlaybackMediaSources` | Medio: llamadas extra a `/status` y `/media-info`; puede alterar el orden de fuentes. | Flag; tests de conteo y orden; no cambiar `MediaSources`. |
| Refrescar streams o duración | `SaveStreams` | Alto: puede cambiar índices de audio/subtítulos en caliente. | Solo con el ítem inactivo; solo añadir, nunca reordenar; flag. |
| Mapear más campos de `media-info` | TOD + `CatalogoMediaStreams` | Medio: puede cambiar direct play/transcode y el comportamiento de audio. | Campos aditivos; probar en Medusa/Android TV; flag. |
| Proveedor de metadatos o NFO | nuevo `IRemoteMetadataProvider` / `strm.py` | Medio: rescans y reidentificación; Medusa guarda IDs de Jellyfin. | Opt-in; no renombrar; no cambiar IDs. |
| Token para `/prepare` y `/lease` en Docker | TOD `http.py` | Bajo para Medusa en host; seguridad si se abre a la LAN. | Token/allowlist opt-in; loopback por defecto. |
| Cambiar `Capabilities` | API | Alto si se quitan features o cambia `api_version`. | Solo añadir; mantener `api_version=1`. |
| Cambiar `HideTextSubtitles` | reproducción | Alto: puede reintroducir el bloqueo de ffmpeg. | No tocar en modo compatibilidad. |

## 5. Plan de pruebas mínimo

Los tests de contrato viven en
`tests/Jellyfin.Plugin.Catalogo.Tests/MedusaContractTests.cs` y
`CatalogoProxyClientTests.cs`. No cambian comportamiento: congelan la API que
consume Medusa.

### Plugin, sin Medusa

- `Capabilities` mantiene `api_version=1` y las features `status` y `prepare`.
- `Status`, `Prepare` y `Lease` conservan forma y códigos.
- `GetPlaybackMediaSources` con un `.strm` de catálogo:
  - frío, sin streams guardados;
  - caliente, con streams guardados;
  - completo e incompleto;
  - conserva `Path`, `Id` y orden de `MediaSources`;
  - no llama a `Prepare` cuando ya está `stream_ready`.
- `HideTextSubtitles` y `IsComplete` mantienen el comportamiento actual.

### Medusa 2.4.2-beta.6

- Película fría: overlay, `Prepare`, poll y arranque.
- Episodio frío de un pack.
- Ítem ya `stream_ready`: sin overlay.
- Pausa, reanudación y seek.
- Cambio de audio y subtítulos.
- Varias versiones: `release` correcto.
- `stream_generation` cambia durante la reproducción: reinicio controlado.
- `503` sin fuente y `404` *fail-open*.
- Reproducción simultánea con Jellyfin iOS.

### Criterio de aceptación

Con el modo nativo apagado, el comportamiento observable debe ser idéntico a
`1.1.4.0`. Con el modo nativo encendido, Medusa debe seguir pasando toda la
matriz anterior.

## 6. Diseño propuesto para el modo nativo

- Añadir `NativeMode` a `PluginConfiguration`, **apagado por defecto**.
- Detectar Medusa por `Authorization`/`X-Emby-Authorization`
  (`Client="Medusa"`) o `X-Emby-Client`. Si hay duda, aplicar el camino de
  compatibilidad.
- Todo comportamiento nuevo va detrás de `NativeMode` y de la detección:
  - preparación server-side en `PlaybackInfo`;
  - prebuffer opcional y acotado;
  - refresco de streams solo con el ítem inactivo.
- No cambiar `Capabilities`, `MediaSources`, `Path` ni `HideTextSubtitles` en
  el camino de compatibilidad.

Estado actual:

- `NativeMode` ya existe en la configuración y está apagado por defecto.
- `NativePrebufferSeconds` existe, por defecto `0` y acotado a `0-30`. Solo
  espera en clientes que no son Medusa y con un estado que puede avanzar.
- `PrepareTimeoutSeconds` existe, por defecto `40`, separado del timeout de
  `Status`. Medusa sigue usando el timeout normal para sus consultas.
- `Capabilities` publica `native_mode` como campo aditivo; Medusa lo ignora.
- La preparación server-side solo se activa con el flag y cuando el cliente
  no es Medusa. Sin contexto HTTP se aplica compatibilidad.
- `MediaSources`, `Path`, `stream_ready` y `HideTextSubtitles` siguen igual.

### Selección de biblioteca y fuentes disponibles en Status (1.2.0.18)

- Cuando TOD resuelve a biblioteca o semilla local (`source` en
  `library`/`local_seed` o `selection.reason == "library"`) sin fijar un
  `release`, `/Medusa/Status` recomienda el `.strm` principal (sin `release`)
  en lugar de una variante torrent fría.
- Si TOD no fija `selection.matched_release_id`, la heurística de respaldo
  prioriza las versiones compatibles marcadas como `available: true` antes que
  las frías.

### Proxy TMDB para personas y créditos (1.2.0.17)

- `TmdbProxyClient` amplía su allowlist con el prefijo `person/` (`person/{id}`,
  `person/{id}/combined_credits`), la ruta exacta `search/person` y el parámetro
  de consulta `query` (mantiene el bloqueo sobre cualquier otra ruta `search/*`
  o parámetro fuera de la lista).

### Refresco incremental, cambios de biblioteca y RunTimeTicks (1.2.0.16)

- `GET /Medusa/Capabilities` añade las features aditivas `library-refresh` y
  `library-changes`.
- `POST /Medusa/Library/Refresh` permite a TOD notificar rutas `.strm` nuevas,
  actualizadas o eliminadas para refrescar únicamente las carpetas afectadas
  (con creación de carpetas de película/temporada, fusión en segundo plano de
  versiones de temporada y ajuste de `DateCreated` cuando `added_at` es más
  reciente).
- `GET /Medusa/Library/Changes` expone el delta incremental en memoria
  (`LibraryChangeTracker`: `revision`, `instance_id`, `reset`, `truncated`,
  `upserted_ids`, `removed_ids`) para que Medusa detecte altas y borrados sin
  consultar la BD completa en cada sondeo.
- `CatalogoMediaSourceManager.PersistEffectiveRunTimeTicksAsync` propaga la
  duración efectiva (`RunTimeTicks`) también a las versiones hermanas de `.strm`
  que aún no tienen duración o conservan el valor de respaldo.

### Recomendación pendiente (1.2.0.15)

Cuando TOD recomienda un release pero Jellyfin aún no expone su MediaSource
(durante un refresco de biblioteca), `/Medusa/Status` devuelve
`recommendation_pending=true` con `recommended_media_source_id=null`. Medusa
debe esperar a que aparezca ese MediaSource en lugar de reproducir la primera
fuente compatible, que podría ser una versión fría o incompatible.

### Audio compatible (1.2.0.14)

- `PreferCompatibleAudio` (configuración del plugin, **encendido por defecto**):
  cuando un `MediaSource` tiene varias pistas de audio, se ocultan de la
  respuesta `TrueHD`/`DTS`/`DTS-HD` si existe al menos una pista
  `AAC`/`AC3`/`EAC3`. Así Jellyfin elige una pista reproducible y hace
  DirectPlay del fichero local sin lanzar ffmpeg/HLS en el servidor.
- Medusa (2.5.x con modo todoterreno) pide `PlaybackInfo` con
  `EnableTranscoding=false`, `EnableDirectPlay=true` y
  `EnableDirectStream=true`; si una pista falla, renegocia `AudioStreamIndex`
  o cambia de versión antes que pedir transcodificación.
- Los clientes que necesiten TrueHD/DTS con passthrough pueden desactivar
  `PreferCompatibleAudio` en la configuración del plugin.

## 7. Rollback

- `NativeMode` apagado devuelve el camino actual.
- Sin migraciones de base de datos.
- Se puede volver a `1.1.4.0` instalando el DLL anterior.
- El manifiesto y el GUID del plugin no cambian.

## 8. Negociación consciente del dispositivo (aditiva)

### Parámetro `device` (opcional)

`GET /Medusa/Status/{itemId}` y `POST /Medusa/Prepare/{itemId}` aceptan
`?device=<JSON URL-encoded>` con esta forma. **Todos los campos son
opcionales**; lo que falte degrada al comportamiento anterior:

```json
{
  "max_width": 1920,
  "video_codecs": ["h264", "hevc"],
  "supports_4k": false,
  "supports_dv": false,
  "supports_hdr10": false,
  "audio_codecs": ["aac", "ac3"],
  "audio_passthrough": "off",
  "preferred_audio": ["castellano"],
  "max_bitrate_bps": 120000000
}
```

El plugin valida el JSON (máximo 4096 caracteres, objeto, campos desconocidos
o mal tipados se ignoran) y lo reenvía a TOD como
`&device=<urlencoded JSON>` en `/status` y `/prepare`. Los parámetros legacy
`max_width`, `supports_4k` y `supports_dv` se mantienen: los valores explícitos
del query ganan; si no vienen, se derivan de `device` para TOD antiguo. Un
cliente que no envíe `device` no verá ningún parámetro nuevo.

### Respuesta de TOD y recomendación

TOD puede añadir, sin romper el contrato:

- `selection`: `{"matched_release_id": 123 | null, "reason":
  "device_match" | "manual" | "none", "score_breakdown": [...]}`.
- `versions[].match_score`: número.

El plugin reenvía `status` **sin reescribirlo**. Usa
`status.selection.matched_release_id` como fuente principal de
`recommended_release_id`/`recommended_media_source_id`; si está ausente o es
`null`, aplica las heurísticas existentes (release pedido si está disponible,
`status.recommended_release_id`, coincidencia por etiqueta/resolución).
`match_score` se publica además en cada entrada de `versions`.

### `media_source_versions`

Array aditivo de `{"media_source_id": string, "release_id": int}` en la
respuesta de `Status`, en el mismo orden que los `MediaSources` de Jellyfin.
Permite a Medusa identificar la versión seleccionada manualmente por
`MediaSource.Id` incluso cuando `ApplyLocalPath` ha sustituido `Path` por una
ruta local sin `?release=`. El plugin no cambia el orden ni los `Id` de las fuentes, y no
modifica `Path` salvo por el `ApplyLocalPath` preexistente; sólo recuerda el
release leído del `.strm`/URL antes de la reescritura.

### Compatibilidad

- `api_version` sigue siendo `1`; no se añaden ni quitan features obligatorias.
- Clientes antiguos (`maxWidth`/`supports4k`/`supportsDv`, sin `device`):
  respuesta idéntica a la descrita en §2.
- TOD antiguo (sin `selection`/`match_score`): recomendación y `versions`
  idénticas a las de 1.1.4.0; `match_score` y `selection` simplemente no
  aparecen.
- Tests de congelación: `DeviceCapabilitiesTests.cs`,
  `CatalogoProxyClientTests.cs` y `DeviceNegotiationTests.cs`.
