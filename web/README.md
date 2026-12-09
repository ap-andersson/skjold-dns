# SkjoldDNS web UI

React, TypeScript and Vite. See the [main README](../README.md#development) for how to run it.

- `npm run dev`: hot reload on http://localhost:5173, passing `/api` on to the server at :5080
- `npm run build`: type check and build into `dist/` (the Docker image serves it)
- `npm run lint`: oxlint
- `npm run gen:api`: regenerate `src/api/schema.d.ts` from the running server's OpenAPI document
