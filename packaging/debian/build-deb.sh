#!/usr/bin/env bash
#
# Builds the Debian package: BackerAgent as a systemd service of the user, YourBacker, and
# rclone. The counterpart of BackerInstaller.iss. The result is in dist/.
#
# The version is that of Directory.Build.props. On any other commit than the one tagged with
# it, the time and the id of the commit follow. For dpkg, 1.4.0~git… comes before 1.4.0, and
# 1.4.0+git… after it, so that a later build is always an update.
#
# Needs the .NET SDK, curl, dpkg-deb and fakeroot.
set -euo pipefail

# Pinned: what we ship changes when we decide to test a new one. The checksum is from
# https://downloads.rclone.org/v<version>/SHA256SUMS. Also update docs/THIRD-PARTY.md.
RCLONE_VERSION=1.76.1
RCLONE_SHA256=4518e2fe43af85d241153f03e85e0fc16f52d89c07425fc500cfa23b8b59d108

cd "$(dirname "${BASH_SOURCE[0]}")/../.."
FILES=packaging/debian

COMMIT="$(git rev-parse HEAD)"
VERSION="$(sed -n 's|.*<Version>\(.*\)</Version>.*|\1|p' Directory.Build.props)"
if ! git tag --points-at HEAD | grep -qxF "v$VERSION"; then
    SIGN='~'
    if git merge-base --is-ancestor "v$VERSION" HEAD 2>/dev/null; then SIGN='+'; fi
    VERSION+="${SIGN}git$(TZ=UTC git show -s --format=%cd --date=format-local:%Y%m%d%H%M%S HEAD).${COMMIT:0:7}"
fi
echo "==> backer $VERSION"

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
mkdir -p dist "$STAGE/opt/backer/contrib"

RCLONE_DEB="dist/rclone-v$RCLONE_VERSION-linux-amd64.deb"
[ -f "$RCLONE_DEB" ] || curl -fsSL --retry 3 -o "$RCLONE_DEB" \
    "https://downloads.rclone.org/v$RCLONE_VERSION/$(basename "$RCLONE_DEB")"
echo "$RCLONE_SHA256  $RCLONE_DEB" | sha256sum --check --strict --quiet
dpkg-deb --fsys-tarfile "$RCLONE_DEB" \
    | tar -x -C "$STAGE/opt/backer/contrib" --strip-components=3 ./usr/bin/rclone

# With .NET inside, so that nothing else has to be installed. Without InvariantGlobalization
# such a program ends at once on a computer that has no libicu.
publish() {
    echo "==> $1"
    dotnet publish "$1" --configuration Release --runtime linux-x64 --self-contained true \
        -p:InvariantGlobalization=true -p:DebugType=none -p:SourceRevisionId="$COMMIT" \
        --output "$STAGE/opt/backer/$2" --verbosity quiet --nologo -clp:ErrorsOnly
}
publish BackerAgent service
publish YourBacker control

# Everybody can read the package. An agent that ran from the source folder leaves a config.json
# with a login there (BAK-115).
if [ -n "$(find "$STAGE" -name 'config.json*' -o -name 'appsettings.*.json')" ]; then
    echo "build-deb.sh: settings of this computer are among the published files" >&2
    exit 1
fi

# As the Windows installer does. A user can still set another one in ~/.config/Backer.
SETTINGS="$STAGE/opt/backer/service/appsettings.json"
sed -i 's|"RClonePath": ".*"|"RClonePath": "/opt/backer/contrib/rclone"|' "$SETTINGS"
grep -q '"RClonePath": "/opt/backer/contrib/rclone"' "$SETTINGS"

install -D $FILES/backeragent.service -t "$STAGE/usr/lib/systemd/user"
install -D $FILES/yourbacker.desktop -t "$STAGE/usr/share/applications"
install -D $FILES/yourbacker-autostart.desktop "$STAGE/etc/xdg/autostart/yourbacker.desktop"
install -D $FILES/copyright -t "$STAGE/usr/share/doc/backer"
for size in 128x128 512x512; do
    install -D "frontend/Poe/wwwroot/icons/icon-$size.png" \
        "$STAGE/usr/share/icons/hicolor/$size/apps/yourbacker.png"
done

# dpkg gives the folders of the system the modes that they have here.
find "$STAGE" -type d -exec chmod 755 {} +
find "$STAGE" -type f -exec chmod 644 {} +
chmod 755 "$STAGE"/opt/backer/{service/{BackerAgent,createdump},control/{YourBacker,createdump},contrib/rclone}

SIZE="$(du -sk "$STAGE" | cut -f1)"
mkdir "$STAGE/DEBIAN"
sed -e "s|@VERSION@|$VERSION|" -e "s|@SIZE@|$SIZE|" $FILES/control.in > "$STAGE/DEBIAN/control"
install -m 755 $FILES/postinst $FILES/prerm "$STAGE/DEBIAN"

OUTPUT="dist/backer_${VERSION}_amd64.deb"
fakeroot dpkg-deb --build --root-owner-group "$STAGE" "$OUTPUT" >/dev/null
echo "==> $OUTPUT ($(du -h "$OUTPUT" | cut -f1))"
