FROM node:22-alpine
WORKDIR /app
COPY package*.json ./
RUN npm ci --ignore-scripts --omit=peer --omit=dev --no-audit --no-fund && npm cache clean --force
COPY contracts.json blue-star.png *.mjs ./
ENTRYPOINT ["node", "cli.mjs"]
CMD ["serve"]
