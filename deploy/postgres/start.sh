#!/bin/sh
# Starts PostgreSQL with TLS. The certificate and key are mounted read-only from deploy/certs (written by ./deploy.ps1 init); PostgreSQL refuses a
# key that others can read, and a mounted file's mode depends on the host, so both are copied with the owner and mode it requires.
set -eu
install -d -m 0700 -o postgres -g postgres /var/run/prism-tls
install -m 0644 -o postgres -g postgres /prism/certs/server.crt /var/run/prism-tls/server.crt
install -m 0600 -o postgres -g postgres /prism/certs/server.key /var/run/prism-tls/server.key
exec docker-entrypoint.sh postgres \
  -c ssl=on \
  -c ssl_cert_file=/var/run/prism-tls/server.crt \
  -c ssl_key_file=/var/run/prism-tls/server.key \
  -c ssl_min_protocol_version=TLSv1.2 \
  -c hba_file=/prism/pg_hba.conf \
  -c password_encryption=scram-sha-256 \
  "$@"
