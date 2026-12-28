// Writes wwwroot/office/vendor/three-<version>.bundle.min.js and its LICENSE. The version is in the file name so a browser's
// cached old bundle can never meet new code (the static files send no Cache-Control).
import { build } from "esbuild";
import { copyFileSync, mkdirSync, readdirSync, readFileSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { join } from "node:path";

const here = fileURLToPath(new URL(".", import.meta.url));
const out = join(here, "../../src/Agent42.Backend/wwwroot/office/vendor");
const version = JSON.parse(readFileSync(join(here, "package.json"), "utf8")).dependencies.three;

mkdirSync(out, { recursive: true });
for (const file of readdirSync(out)) if (/^three-.*\.bundle\.min\.js$/.test(file)) rmSync(join(out, file));

await build({
  absWorkingDir: here,
  entryPoints: ["entry.js"],
  outfile: join(out, `three-${version}.bundle.min.js`),
  bundle: true,
  minify: true,
  format: "esm",
  target: "es2020",
  legalComments: "none",
  banner: { js: `/*! three ${version} | MIT licence, see LICENSE | built by tools/office-vendor */` },
});
copyFileSync(join(here, "node_modules/three/LICENSE"), join(out, "LICENSE"));
