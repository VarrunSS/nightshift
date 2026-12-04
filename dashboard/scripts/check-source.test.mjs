// Tests for check-source.mjs: the real source passes, and each kind of risky code is caught. Run with `node --test scripts/`.
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { findViolations } from './check-source.mjs';

test('the dashboard source has no way to render text as markup, no inline styles and no other token store', () => {
  assert.deepEqual(findViolations('src'), []);
});

const CASES = [
  ['this.el.nativeElement.innerHTML = text;', 'innerHTML'],
  ['<div [innerHTML]="summary"></div>', 'innerHTML'],
  ['el.outerHTML = text;', 'outerHTML'],
  ['el.insertAdjacentHTML("beforeend", text);', 'insertAdjacentHTML'],
  ['sanitizer.bypassSecurityTrustHtml(text)', 'bypassSecurityTrust'],
  ['constructor(private s: DomSanitizer) {}', 'DomSanitizer'],
  ["@Component({ styles: ['a { color: red }'] })", 'inline <style>'],
  ["@Component({ styleUrl: './x.scss' })", 'inline <style>'],
  ['<p style="color: red">x</p>', 'style attribute'],
  ['<p [attr.style]="s">x</p>', 'style attribute'],
  ['eval(text)', 'eval'],
  ['new Function(text)', 'new Function'],
  ["new EventSource('/api/v1/stream')", 'EventSource'],
  ["localStorage.setItem('t', token)", 'sessionStorage'],
  ["document.cookie = 'a=b'", 'cookies'],
];

for (const [code, mention] of CASES) {
  test(`fails on ${code}`, () => {
    const dir = mkdtempSync(join(tmpdir(), 'ns-source-'));
    try {
      writeFileSync(join(dir, 'bad.ts'), `${code}\n`);
      const found = findViolations(dir);
      assert.equal(found.length > 0, true, `expected a violation for: ${code}`);
      assert.match(found.join('\n'), new RegExp(mention));
    } finally {
      rmSync(dir, { recursive: true, force: true });
    }
  });
}

test('comments and spec files may mention the forbidden names', () => {
  const dir = mkdtempSync(join(tmpdir(), 'ns-source-'));
  try {
    writeFileSync(join(dir, 'a.ts'), '// never innerHTML here\n/**\n * not bypassSecurityTrustHtml either\n */\nexport const x = 1;\n');
    writeFileSync(join(dir, 'a.spec.ts'), "expect(text).not.toContain('innerHTML');\n");
    assert.deepEqual(findViolations(dir), []);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
