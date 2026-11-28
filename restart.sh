#!/bin/bash
# 2026-10-25 改为由 systemd (aichatapp.service) 管理，开机自启、崩溃自动重启
export PATH="/home/ubuntu/.dotnet:/home/ubuntu/.local/bin:$PATH"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

echo "[$(date '+%Y-%m-%d %H:%M:%S')] === Restarting AiChatApp ==="

echo "Building AiChatApp..."
/home/ubuntu/.dotnet/dotnet build "$SCRIPT_DIR/AiChatApp/AiChatApp.csproj" -c Debug > /dev/null || { echo "ERROR: Build failed."; exit 1; }

echo "Restarting aichatapp.service..."
sudo systemctl restart aichatapp

for i in $(seq 1 30); do
    ss -tln | grep -q ':5000 ' && break
    sleep 1
done
systemctl is-active aichatapp
echo "Log: $SCRIPT_DIR/app.log"
