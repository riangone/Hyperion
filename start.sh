#!/bin/bash
# 2026-10-25 改为由 systemd (aichatapp.service) 管理
export PATH="/home/ubuntu/.dotnet:/home/ubuntu/.local/bin:$PATH"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "Building AiChatApp..."
/home/ubuntu/.dotnet/dotnet build "$SCRIPT_DIR/AiChatApp/AiChatApp.csproj" -c Debug > /dev/null || { echo "ERROR: Build failed."; exit 1; }

echo "Starting aichatapp.service..."
sudo systemctl start aichatapp
echo "Logs are being written to app.log"
