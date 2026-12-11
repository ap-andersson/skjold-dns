// Settings for Mozilla's web-ext tool (npm run lint / start / build / sign).
export default {
  ignoreFiles: ["package.json", "package-lock.json", "web-ext-config.mjs", "README.md", "node_modules"],
  build: { overwriteDest: true },
};
