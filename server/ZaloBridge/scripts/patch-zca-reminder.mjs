import { readFileSync, writeFileSync } from "node:fs";

// zca-js 2.1.2 assumes the decrypted reminder payload is always a JSON string.
// Preserve the SDK request, authentication and rate-limit boundary; only accept
// an already-decoded payload as well. Fail the build on an unexpected SDK version.
const root = new URL("../node_modules/zca-js/", import.meta.url);
const pkg = JSON.parse(readFileSync(new URL("package.json", root), "utf8"));
if (pkg.version !== "2.1.2") throw new Error("Review zca-js reminder compatibility patch");
const file = new URL("dist/apis/getListReminder.js", root);
const before = "return JSON.parse(result.data);";
const after = 'return typeof result.data === "string" ? JSON.parse(result.data) : result.data;';
const source = readFileSync(file, "utf8");
if (!source.includes(after)) {
  if (source.split(before).length !== 2) throw new Error("Unexpected zca-js reminder parser");
  writeFileSync(file, source.replace(before, after));
}
