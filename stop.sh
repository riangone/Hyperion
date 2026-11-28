#!/bin/bash
# 2026-10-25 改为由 systemd (aichatapp.service) 管理；只停止当前运行，不取消开机自启
sudo systemctl stop aichatapp
echo "App stopped."
