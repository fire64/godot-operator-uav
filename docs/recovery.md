# Восстановление окружения после сброса песочницы

Что сохраняется между перезапусками: всё внутри `/home/z/my-project/`.
Что НЕ сохраняется: apt-пакеты (xvfb, mesa), процессы, переменные окружения.

## Карта путей

| Что | Где |
|---|---|
| Код проекта (git-репозиторий) | `/home/z/my-project/godot_osm_render` |
| Godot 4.7.2 .NET | `/home/z/my-project/tools/godot/Godot_v4.7.2-stable_mono_linux_x86_64/Godot_v4.7.2-stable_mono_linux.x86_64` |
| .NET 8 SDK | `/home/z/my-project/tools/dotnet/dotnet` |
| Токены Mapbox (не в git!) | `/home/z/my-project/secrets/mapbox_tokens.json` |
| Токен GitHub для пуша (не в git!) | `/home/z/my-project/secrets/gh_token` |
| Кэш тайлов | `/home/z/my-project/tile_cache/{terrain,satellite}` |
| Вспомогательные скрипты | `/home/z/my-project/scripts/` |
| Скриншоты прогонов | `/home/z/my-project/godot_osm_render/screenshots/` |
| Логи прогонов | `/home/z/my-project/godot_osm_render/docs/logs/` |

## Режимы запуска (v0.87)

- `GOR_GAME=1` — **по умолчанию**: старт игры «Оператор БПЛА» через главное меню.
- `GOR_GAME=0` — режим разработки рендерера (4 ракурса и т.д.).
- CI-прогон рендерера: `GOR_FLY=0 GOR_GAME=0` (run_stage1.sh делает это сам).
- Автопрогон игры: `GOR_GAME_AUTO=smoke` (headless) или `GOR_GAME_AUTO=1` (Xvfb,
  со скриншотами). Снимок меню: `GOR_MENU_SHOT=1`.

## Порядок восстановления

1. **APT-пакеты** (если пропали): `sudo apt-get install -y xvfb mesa-utils libgl1-mesa-dri`
   (в текущей песочнице нет sudo — если пакетов нет, проверить `ls /usr/lib/x86_64-linux-gnu/dri/swrast_dri.so`;
   в прошлых запусках xvfb и mesa уже были в базовом образе).
   ВНИМАНИЕ (2026-11-28): в свежих базовых образах есть `Xvfb`, но **нет `xauth`** —
   `xvfb-run` падает («xauth command not found»). `scripts/run_stage1.sh` запускает
   `Xvfb :N` напрямую (N = 90 + RANDOM%20) без аутентификации — не откатывать на xvfb-run.

2. **Переменные окружения**: `source /home/z/my-project/scripts/env.sh`
   (задаёт `DOTNET_ROOT`, `GODOT_BIN`, пути к токенам/кэшу).

3. **Godot и .NET** лежат в `/home/z/my-project/tools/` и перезапуск песочницы переживают.
   Если пропали — переустановка:
   - .NET: `bash /home/z/my-project/scripts/dotnet-install.sh --channel 8.0 --install-dir /home/z/my-project/tools/dotnet`
   - Godot: `bash /home/z/my-project/scripts/fetch_godot.sh` (качает последний стабильный релиз godotengine/godot, linux x86_64, .NET-сборку)

4. **Сборка**: `cd /home/z/my-project/godot_osm_render && $DOTNET_ROOT/dotnet build`

4a. **Импорт ресурсов Godot** (2026-12-06: свежий клон/чистка `.godot` ломает
   загрузку .tres-материалов — `Error loading resource`, самотест Ф11.1 краснеет;
   `.godot/imported` не переносится git'ом): `GOR_FLY=0 GOR_GAME=0 "$GODOT_BIN"
   --headless --path . --import` — пересобирает `.godot/imported` (~1020
   ресурсов, ~1-2 мин). Повторять после добавления новых текстур.

5. **Прогон этапа 1 со скриншотами**: `bash /home/z/my-project/scripts/run_stage1.sh`

6. **Проверка скриншотов на «пустоту»**: `python3 /home/z/my-project/scripts/verify_shots.py godot_osm_render/screenshots/stage1_pose*.png`

## Пуш в GitHub

```bash
cd /home/z/my-project/godot_osm_render
git add -A && git commit -m "..."
git push origin main
# remote уже содержит токен (был при клонировании); если сбросился:
# git remote set-url origin "https://x-access-token:$(cat /home/z/my-project/secrets/gh_token)@github.com/fire64/godot_osm_render.git"
```

## Известные особенности

- Godot 4.7: `Mesh.ArrayType.TexUV` (не TexUv), `Rect2I` (заглавная I),
  `Image.LoadPngFromBuffer/LoadJpgFromBuffer` — инстанс-методы, возвращают `Error`.
- Спутниковые тайлы Mapbox приходят JPEG-ом при расширении `.png` — загрузчик `src/ImageLoader.cs` определяет формат по магическим байтам.
- Рендер: только `gl_compatibility` + `--rendering-driver opengl3`; Vulkan ICD в песочнице нет.
- Для llvmpipe: `LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe` (задаются в `run_stage1.sh`).
- `ilspycmd` (если нужен разбор API GodotSharp): `~/.dotnet/tools/ilspycmd`, запускать с `DOTNET_ROLL_FORWARD=LatestMajor`.
