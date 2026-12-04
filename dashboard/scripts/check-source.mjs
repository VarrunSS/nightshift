// Fails when the dashboard's source could render untrusted text as HTML or run it as code, or would add inline styles
// the page CSP blocks. Run by `npx task lint` and by src/app/security.spec.ts. Usage: node scripts/check-source.mjs [dir]
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

const RULES = [
  [/innerHTML/, 'innerHTML (and [innerHTML]) render text as markup'],
  [/outerHTML/, 'outerHTML renders text as markup'],
  [/insertAdjacentHTML/, 'insertAdjacentHTML renders text as markup'],
  [/bypassSecurityTrust/, 'bypassSecurityTrust* switches Angular sanitising off'],
  [/DomSanitizer/, 'DomSanitizer is only needed to bypass sanitising'],
  [/document\.write/, 'document.write renders text as markup'],
  [/\beval\s*\(/, 'eval runs text as code'],
  [/new\s+Function\s*\(/, 'new Function runs text as code'],
  [/\bstyleUrls?\s*:/, 'component styles become inline <style> elements; put styles in src/styles.scss'],
  [/\bstyles\s*:/, 'component styles become inline <style> elements; put styles in src/styles.scss'],
  [/\bstyle\s*=\s*["'{]/, 'a style attribute is blocked by the page CSP'],
  [/\[attr\.style\]/, 'a style attribute is blocked by the page CSP'],
  [/<style[\s>]/, 'an inline <style> is blocked by the page CSP'],
  [/localStorage/, 'the token must stay in sessionStorage; do not use localStorage'],
  [/document\.cookie/, 'no cookies: the token is a bearer header only'],
  [/EventSource/, 'EventSource cannot send the Authorization header; use fetch (StreamService)'],
];

export function findViolations(root) {
  const found = [];
  const walk = (dir) => {
    for (const name of readdirSync(dir)) {
      const path = join(dir, name);
      if (statSync(path).isDirectory()) {
        walk(path);
      } else if (/\.(ts|html|scss)$/.test(name) && !/\.spec\.ts$/.test(name)) {
        readFileSync(path, 'utf8')
          .split('\n')
          .forEach((line, index) => {
            const code = line.replace(/\/\/.*$/, '');
            for (const [pattern, why] of RULES) {
              if (pattern.test(code) && !/^\s*(\*|\/\*)/.test(line)) {
                found.push(`${relative(process.cwd(), path)}:${index + 1}: ${why}`);
              }
            }
          });
      }
    }
  };
  walk(root);
  return found;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const root = process.argv[2] ?? 'src';
  const found = findViolations(root);
  if (found.length > 0) {
    console.error(`check-source: ${found.length} problem(s)\n${found.join('\n')}`);
    process.exit(1);
  }
  console.log('check-source: ok');
}
