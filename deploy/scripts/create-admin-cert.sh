#!/usr/bin/env bash
# Creates the admin CA (first run only) and a client certificate for one admin PC.
# Usage: sudo bash create-admin-cert.sh <pc-name>     e.g. sudo bash create-admin-cert.sh office-pc
set -euo pipefail

NAME="${1:?Usage: sudo bash create-admin-cert.sh <pc-name>}"
DIR=/etc/nginx/admin-ca
mkdir -p "$DIR"
cd "$DIR"
chmod 700 "$DIR"

if [ ! -f ca.key ]; then
  echo "Creating admin CA..."
  openssl genrsa -out ca.key 4096
  openssl req -x509 -new -key ca.key -days 3650 -out ca.crt -subj "/CN=FaceAttendance Admin CA"
fi

echo "Creating certificate for '$NAME'..."
openssl genrsa -out "$NAME.key" 2048
openssl req -new -key "$NAME.key" -out "$NAME.csr" -subj "/CN=$NAME"
openssl x509 -req -in "$NAME.csr" -CA ca.crt -CAkey ca.key -CAcreateserial -days 825 -out "$NAME.crt"
echo "Choose an export password (you'll type it when installing on the PC):"
openssl pkcs12 -export -out "/root/$NAME.p12" -inkey "$NAME.key" -in "$NAME.crt"
rm -f "$NAME.csr" "$NAME.key"
chmod 644 ca.crt

echo
echo "Done. Copy /root/$NAME.p12 to the admin PC, install it, then delete it:  rm /root/$NAME.p12"
