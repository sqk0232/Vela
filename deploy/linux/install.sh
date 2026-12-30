#!/bin/sh
set -eu
umask 077
fail() { echo "$1" >&2; exit 1; }
case "$#:${1:-}" in
    0:) service=no ;;
    1:--service) service=yes ;;
    *) fail '用法: sh ./install.sh [--service]' ;;
esac
root=$(CDPATH= cd -P -- "$(dirname -- "$0")" && pwd)
cli="$root/vela"
if [ ! -f "$cli" ]; then cli="$root/cli/vela"; fi
[ -f "$cli" ] && [ ! -L "$cli" ] || { echo '找不到本包的 vela 文件.' >&2; exit 1; }
bin="${HOME:?}/.local/bin"
link="$bin/vela"
existing=$(command -v vela || true)
if [ -n "$existing" ] && [ "$existing" != "$link" ]; then
    echo "已有同名命令, 请先处理 $existing" >&2
    exit 1
fi
if [ -e "$link" ] || [ -L "$link" ]; then
    [ "$(readlink -- "$link" || true)" = "$cli" ] || { echo "保留已有文件 $link, 未安装." >&2; exit 1; }
fi
check_linger() {
    linger=$(loginctl show-user "$(id -u)" -p Linger --value) && [ "$linger" = yes ] ||
        fail '开机运行需要 Linger=yes. 请确认账号策略后手动执行 loginctl enable-linger, 这会影响该账号所有用户服务. 安装脚本不修改此设置.'
}
if [ "$service" = yes ]; then
    template="$root/vela.service"
    [ -f "$template" ] && [ ! -L "$template" ] || fail '找不到本包的 vela.service.'
    units="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
    unit="$units/vela.service"
    wants="$units/default.target.wants/vela.service"
    for file in "$unit" "$wants"; do
        [ ! -e "$file" ] && [ ! -L "$file" ] || fail "保留已有文件 $file, 未安装服务."
    done
    check_linger
    state=$(systemctl --user show vela.service --property=LoadState,ActiveState) ||
        [ "$?" -eq 4 ] || fail '无法访问 systemd 用户管理器, 请在当前账号的 systemd 用户会话中安装服务.'
    [ "$(printf '%s\n' "$state" | LC_ALL=C sort)" = "$(printf 'ActiveState=inactive\nLoadState=not-found')" ] ||
        fail '已有 vela.service 或无法确认其状态, 未安装服务.'
fi
chmod u+x "$cli"
if [ "$service" = yes ]; then
    status=$("$cli" status --json) || fail '无法检查 Vela 后台.'
    case "$status" in
        '{"running":false,'*) ;;
        *) fail '请先结束同账号的手动或临时后台, 确认已停止后重试.' ;;
    esac
fi
config="$(dirname -- "$cli")/Config/vela.json"
if [ ! -e "$config" ] && [ ! -L "$config" ]; then "$cli" config init; fi
"$cli" config check
mkdir -p "$bin"
if [ ! -L "$link" ]; then ln -sT -- "$cli" "$link"; fi
echo "已链接 $link 到 $cli. 保留当前解压目录."
if [ "$service" = yes ]; then
    # 保留临时文件的硬链接用于识别本次注册, 不用 disable 清除其他已有链接.
    mkdir -p "$units"
    tmp=$(mktemp "$units/.vela.XXXXXXXX")
    rollback() {
        set +e
        if [ ! -L "$unit" ] && [ "$unit" -ef "$tmp" ]; then
            if [ "$started" = yes ]; then
                owns_unit && systemctl --user stop vela.service || echo '请检查 vela.service 是否已停止.' >&2
            fi
            if [ -L "$wants" ] && [ "$wants" -ef "$tmp" ]; then unlink -- "$wants"; fi
            unlink -- "$unit"
            systemctl --user daemon-reload || echo '请手动执行 systemctl --user daemon-reload.' >&2
        fi
        unlink -- "$tmp"
        echo '服务安装未完成, 保留普通安装和配置.' >&2
    }
    owns_unit() {
        fragment=$(systemctl --user show vela.service --property=FragmentPath --value) &&
            [ "$fragment" = "$unit" ] && [ "$unit" -ef "$tmp" ]
    }
    started=no
    trap rollback EXIT
    trap 'exit 1' HUP INT TERM
    cp -- "$template" "$tmp"
    ln -T -- "$tmp" "$unit"
    systemctl --user daemon-reload
    owns_unit || fail 'systemd 未加载本次安装的单元.'
    overrides=$(systemctl --user show vela.service --property=DropInPaths --value)
    [ -z "$overrides" ] || fail '已有额外的服务配置, 未启动服务.'
    started=yes
    systemctl --user enable --now vela.service
    enabled=$(systemctl --user is-enabled vela.service)
    [ "$enabled" = enabled ] && [ -L "$wants" ] && [ "$wants" -ef "$tmp" ] ||
        fail '未确认 vela.service 已持久启用.'
    # Type=simple 可能先于后台管道就绪, 确认响应来自本单元的主进程.
    for attempt in 1 2 3 4 5; do
        pid=$(systemctl --user show vela.service --property=MainPID --value)
        if status=$("$cli" status --json) && [ "$pid" -gt 0 ]; then
            case "$status" in
                '{"running":true,"pid":'"$pid"','*'"mode":"systemd"'*) break ;;
            esac
        fi
        [ "$attempt" -lt 5 ] || fail '未收到 vela.service 后台响应.'
        sleep 1
    done
    systemctl --user is-active --quiet vela.service || fail '未确认 vela.service 正在运行.'
    check_linger
    trap - EXIT HUP INT TERM
    unlink -- "$tmp"
    echo '已安装并启动 vela.service, 开机自动运行.'
else
    echo '仅安装命令, 未修改服务和自启动设置.'
fi
case ":${PATH:-}:" in
    *:"$bin":*) ;;
    *) echo '当前会话请执行 export PATH="$HOME/.local/bin:$PATH"' ;;
esac
