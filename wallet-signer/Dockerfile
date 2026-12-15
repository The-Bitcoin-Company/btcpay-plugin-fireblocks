# Optional host image; ordinary Fireblocks Flow does not need this image.
FROM node:24.22.3-bookworm-slim AS signer
WORKDIR /signer
COPY package.json package-lock.json ./
RUN npm ci --omit=dev --ignore-scripts --no-audit --no-fund
COPY signer.mjs wallet.mjs sweep.mjs ./

FROM btcpayserver/btcpayserver:2.5.0
COPY --from=signer /usr/local/bin/node /usr/local/bin/node
COPY --from=signer /signer /opt/btcpay-fireblocks-wallet
RUN printf '%s' '{"operation":"probe"}' | node --tls-min-v1.3 /opt/btcpay-fireblocks-wallet/signer.mjs
