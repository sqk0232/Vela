#!/bin/sh
set -eu
root=$(CDPATH= cd -P -- "$(dirname -- "$0")" && pwd)
link="${HOME:?}/.local/bin/vela"
for units in "$HOME/.config/systemd/user" "${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"; do
    for file in "$units/vela.service" "$units/default.target.wants/vela.service"; do
        if [ -e "$file" ] || [ -L "$file" ]; then
            echo "检测到 $file, 请先核实并移除本包的服务, 保留 $link." >&2
            exit 1
        fi
    done
done
target=$(readlink -- "$link" || true)
case "$target" in
    "$root/vela"|"$root/cli/vela") unlink -- "$link"; echo "已移除 $link, 程序和配置保留." ;;
    *) echo "非本包创建的链接, 保留 $link." >&2; exit 1 ;;
esac
