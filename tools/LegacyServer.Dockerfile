# Test-only: newer glibc avoids legacy vsyscall crashes under ARM64 QEMU.
# MongoDB executables and their non-glibc dependencies are copied unmodified.
FROM docker.io/library/mongo:2.6 AS source26
FROM docker.io/library/mongo:3.0 AS source30

FROM docker.io/library/debian:bookworm-slim AS base
WORKDIR /data/db
EXPOSE 27017

FROM base AS mongo26
COPY --from=source26 /usr/local/bin/mongod /usr/bin/mongod
COPY --from=source26 /usr/lib/x86_64-linux-gnu/libstdc++.so.6 /usr/lib/x86_64-linux-gnu/
COPY --from=source26 /lib/x86_64-linux-gnu/libgcc_s.so.1 /usr/lib/x86_64-linux-gnu/

FROM base AS mongo30
COPY --from=source30 /usr/bin/mongod /usr/bin/mongod
COPY --from=source30 /usr/lib/x86_64-linux-gnu/libssl.so.1.0.0 /usr/lib/x86_64-linux-gnu/
COPY --from=source30 /usr/lib/x86_64-linux-gnu/libcrypto.so.1.0.0 /usr/lib/x86_64-linux-gnu/
COPY --from=source30 /lib/x86_64-linux-gnu/libz.so.1 /usr/lib/x86_64-linux-gnu/
COPY --from=source30 /lib/x86_64-linux-gnu/libgcc_s.so.1 /usr/lib/x86_64-linux-gnu/
