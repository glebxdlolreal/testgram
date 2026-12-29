FROM rust:1.96.1-bookworm AS engine
WORKDIR /src
COPY testnet.patch /tmp/testnet.patch
RUN git init . && git remote add origin https://github.com/dkaraush/wallet-engine.git && \
    git fetch --depth 1 origin 5c65e47cb8d68727c20d89382d0bc51292486b9a && git checkout --detach FETCH_HEAD && \
    git apply --check /tmp/testnet.patch && git apply /tmp/testnet.patch && \
    cargo build --release --locked -j 2 -p wallet-engine --bin testgram

FROM node:22-bookworm-slim
WORKDIR /app
COPY package*.json ./
RUN npm ci --ignore-scripts --omit=dev && mkdir -p /run/testgram /run/dc1 /run/dc2 /run/dc3 /state /vault && \
    chown 1654:1654 /run/testgram /run/dc1 /run/dc2 /run/dc3 /state /vault && chmod 700 /vault /state
COPY --from=engine /src/target/release/testgram bin/testgram
COPY *.mjs ./
USER 1654:1654
CMD ["node","server.mjs"]
