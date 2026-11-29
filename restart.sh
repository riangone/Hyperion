#!/bin/bash
# 2026-10-25 改为由 systemd (aichatapp.service) 管理，开机自启、崩溃自动重启
#
# 用法: ./restart.sh [--now]
#   默认: 构建后写入重启标记，由服务内的 DeferredRestartService 在没有进行中的回复时自行退出，
#         systemd (Restart=always) 随即启动新构建。AI（服务的子进程）执行本脚本也不会把自己杀掉。
#   --now: 构建后立即 systemctl restart（进行中的回复会被中断并标注）。仅限人工使用。
export PATH="/home/ubuntu/.dotnet:/home/ubuntu/.local/bin:$PATH"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SERVICE=aichatapp
MARKER="$SCRIPT_DIR/AiChatApp/.restart-requested"
NOW=0
[ "$1" = "--now" ] && NOW=1

echo "[$(date '+%Y-%m-%d %H:%M:%S')] === Restarting AiChatApp ==="

echo "Building AiChatApp..."
/home/ubuntu/.dotnet/dotnet build "$SCRIPT_DIR/AiChatApp/AiChatApp.csproj" -c Debug > /dev/null || { echo "ERROR: Build failed."; exit 1; }

wait_for_port() {
    for i in $(seq 1 30); do
        ss -tln | grep -q ':5000 ' && break
        sleep 1
    done
    systemctl is-active "$SERVICE"
    echo "Log: $SCRIPT_DIR/app.log"
}

if [ "$NOW" = 1 ] || ! systemctl is-active --quiet "$SERVICE"; then
    echo "Restarting $SERVICE.service now..."
    rm -f "$MARKER"
    sudo systemctl restart "$SERVICE"
    wait_for_port
    exit 0
fi

touch "$MARKER"

# 在服务内部（AI 执行的 CLI）调用时立即返回：重启要等这条回复结束后才会发生。
if grep -q "$SERVICE.service" /proc/self/cgroup 2>/dev/null; then
    echo "Restart scheduled: $SERVICE will restart automatically after all in-progress replies (including this one) finish."
    echo "Do not wait for it. Finish your reply now."
    exit 0
fi

# 人工调用：等待服务自行重启（PID 变化）。
OLD_PID=$(systemctl show -p MainPID --value "$SERVICE")
echo "Restart scheduled; waiting for in-progress replies to finish (Ctrl+C to stop waiting, --now to force)..."
for i in $(seq 1 120); do
    sleep 1
    NEW_PID=$(systemctl show -p MainPID --value "$SERVICE")
    if [ "$NEW_PID" != "$OLD_PID" ] && [ "$NEW_PID" != "0" ]; then
        wait_for_port
        exit 0
    fi
done
echo "Still pending: replies are in progress. The service restarts by itself when they finish (forced after Restart:MaxDeferMinutes)."
