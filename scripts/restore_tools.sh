#!/bin/bash
# Восстановление инструментов после переработки сандбокса:
#   tools/dotnet (SDK 8.0.428) + Godot 4.7.2-stable mono + кеш .godot/imported
# Использование: bash /home/z/my-project/scripts/restore_tools.sh
set -e
mkdir -p /tmp/dl && cd /tmp/dl

# 1) dotnet SDK
if [ ! -x /home/z/my-project/tools/dotnet/dotnet ]; then
  echo "== dotnet SDK 8.0.428"
  curl -sSL -o dotnet-sdk.tar.gz https://builds.dotnet.microsoft.com/dotnet/Sdk/8.0.428/dotnet-sdk-8.0.428-linux-x64.tar.gz
  mkdir -p /home/z/my-project/tools/dotnet
  tar -xzf dotnet-sdk.tar.gz -C /home/z/my-project/tools/dotnet
fi
/home/z/my-project/tools/dotnet/dotnet --version

# 2) Godot mono
GODOT_DIR=/home/z/my-project/tools/godot
GODOT_BIN="$GODOT_DIR/Godot_v4.7.2-stable_mono_linux_x86_64/Godot_v4.7.2-stable_mono_linux.x86_64"
if [ ! -x "$GODOT_BIN" ]; then
  echo "== Godot 4.7.2-stable mono"
  curl -sSL -o godot.zip "https://github.com/godotengine/godot-builds/releases/download/4.7.2-stable/Godot_v4.7.2-stable_mono_linux_x86_64.zip"
  mkdir -p "$GODOT_DIR"
  unzip -q -o godot.zip -d "$GODOT_DIR/"
fi
ls -la "$GODOT_BIN"

# 3) кеш импорта ресурсов Godot (после вычистки .godot/imported материалы не грузятся)
# Godot-mono ищет dotnet в PATH и hostfxr по DOTNET_ROOT — обязательно экспортировать ДО запуска
export DOTNET_ROOT=/home/z/my-project/tools/dotnet
export PATH="$DOTNET_ROOT:$PATH"
if [ ! -d /home/z/my-project/.godot/imported ] || [ -z "$(ls /home/z/my-project/.godot/imported 2>/dev/null)" ]; then
  echo "== godot --import"
  timeout 560 "$GODOT_BIN" --headless --import --path /home/z/my-project > /tmp/import.log 2>&1 || true
  grep -c "import" /tmp/import.log || true
fi
echo "== done"
