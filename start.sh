#!/bin/bash
# 2026-10-25 改为由 systemd (hyperion.service) 管理
export PATH="/home/ubuntu/.dotnet:/home/ubuntu/.local/bin:$PATH"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "Building Hyperion..."
/home/ubuntu/.dotnet/dotnet build "$SCRIPT_DIR/Hyperion/Hyperion.csproj" -c Debug > /dev/null || { echo "ERROR: Build failed."; exit 1; }

echo "Starting hyperion.service..."
sudo systemctl start hyperion
echo "Logs are being written to app.log"
