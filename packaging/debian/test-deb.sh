#!/usr/bin/env bash
#
# Installs the package, starts the agent, updates, and removes everything again. For a computer
# that is thrown away afterwards: the workflow's, or a container with systemd. Run it as an
# ordinary user with sudo. The agent gets no account and an address where no server is.
#
#   packaging/debian/test-deb.sh dist/backer_<version>_amd64.deb
set -euo pipefail

if [ "${GITHUB_ACTIONS:-}" != true ] && ! systemd-detect-virt --container --quiet; then
    echo "test-deb.sh: not on a computer that somebody uses, it would replace their agent" >&2
    exit 1
fi

DEB="$(realpath "$1")"
VERSION="$(dpkg-deb -f "$DEB" Version)"
UNIT=backeragent.service
CONFIG="$HOME/.config/Backer"

step() { echo "==> $*"; }
fail() { echo "FAILED: $*" >&2; journalctl --user -u $UNIT -n 40 --no-pager >&2 || true; exit 1; }
agent() { curl -fsS --max-time 10 "http://localhost:5931$1" "${@:2}"; }
pid() { systemctl --user show -P MainPID $UNIT; }

step "The user has a service manager, also without a login"
sudo loginctl enable-linger "$USER"
export XDG_RUNTIME_DIR="/run/user/$(id -u)"
for _ in $(seq 20); do systemctl --user list-units >/dev/null 2>&1 && break; sleep 0.5; done
systemctl --user list-units >/dev/null

step "Install $VERSION"
sudo apt-get update -qq
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends "$DEB" >/dev/null
[ "$(dpkg-query -W -f '${Version}' backer)" = "$VERSION" ]
systemd-analyze --user verify /usr/lib/systemd/user/$UNIT

step "Nobody has an agent yet"
[ "$(systemctl --user is-enabled $UNIT || true)" = disabled ] || fail "enabled by the installation"
[ "$(systemctl --user is-active $UNIT || true)" = inactive ] || fail "started by the installation"

step "Opening YourBacker starts the agent"
mkdir -p "$CONFIG"
echo '{"HannibalServiceClient":{"BaseUrl":"http://localhost:1"},"IdentityApiServiceClient":{"BaseUrl":"http://localhost:1"}}' \
    > "$CONFIG/appsettings.json"
# As from the application menu, and for a new user: a font cache that is not there yet once made
# it crash. It stays open, so running into the time limit is what should happen.
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq xvfb >/dev/null
CODE=0
HOME="$(mktemp -d)" timeout 15 xvfb-run -a \
    $(sed -n 's/^Exec=//p' /usr/share/applications/yourbacker.desktop) || CODE=$?
[ $CODE = 124 ] || fail "YourBacker ended with $CODE"
systemctl --user is-active --quiet $UNIT || fail "the agent did not start"
systemctl --user is-enabled --quiet $UNIT || fail "the agent will not start at the next login"
ANSWER="$(agent /version)"
echo "$ANSWER"
[[ "$ANSWER" == *"\"${VERSION%%[+~]*}\""* ]] || fail "another version"
[[ "$VERSION" != *git* || "$ANSWER" == *"\"${VERSION##*.}"* ]] || fail "another commit"
/opt/backer/contrib/rclone version | head -1

step "Only this computer can reach it"
PORTS="$(ss -Hltn 'sport = :5931 or sport = :53682' | awk '{print $4}')"
grep -q ':5931$' <<<"$PORTS" && grep -q ':53682$' <<<"$PORTS" || fail "listens on: $PORTS"
! grep -vE '^(127\.0\.0\.1|\[::1\]):' <<<"$PORTS" || fail "open to the network"

step "Its settings are the user's own"
agent /config -X PUT -H 'Content-Type: application/json' \
    -d '{"urlSignalR":"http://localhost:1","backerUsername":"nobody@example.com","backerPassword":"example","autostart":false}'
[ "$(stat -c '%a %U' "$CONFIG/config.json")" = "600 $USER" ] || fail "config.json is $(stat -c '%a %U' "$CONFIG/config.json")"
[ "$(stat -c %a "$CONFIG/backer-rclone.conf")" = 600 ] || fail "others can read backer-rclone.conf"

step "There is none for root"
sudo loginctl enable-linger root
for _ in $(seq 20); do sudo systemctl --user --machine 0@ list-units >/dev/null 2>&1 && break; sleep 0.5; done
sudo systemctl --user --machine 0@ start $UNIT
[ "$(sudo systemctl --user --machine 0@ is-active $UNIT || true)" = inactive ] || fail "root has an agent"

step "An update restarts it"
BEFORE="$(pid)"
sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --reinstall "$DEB" >/dev/null
systemctl --user is-active --quiet $UNIT || fail "not running after the update"
[ "$(pid)" != "$BEFORE" ] || fail "still the old process"
agent /version >/dev/null

step "Removing it stops the agent and leaves the settings"
sudo apt-get remove -y -qq backer >/dev/null
! agent /version >/dev/null 2>&1 || fail "still running"
[ ! -e /opt/backer ] && [ ! -e /usr/lib/systemd/user/$UNIT ] && [ ! -e /etc/xdg/autostart/yourbacker.desktop ] || fail "files are left"
[ -f "$CONFIG/config.json" ] || fail "the settings are gone"

echo "OK"
