import { expect, test } from '@playwright/test';

const url = process.env['E2E_URL']!;
const token = process.env['E2E_TOKEN']!;
const control = process.env['E2E_CONTROL']!;

async function post<T>(path: string, body?: unknown): Promise<T> {
  const response = await fetch(`${control}${path}`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    throw new Error(`${path} answered ${response.status}`);
  }
  return (await response.json()) as T;
}

test('sign in, watch a shift change live, and read its transcript as text', async ({ page }) => {
  const violations: string[] = [];
  const consoleErrors: string[] = [];
  page.on('console', (message) => {
    if (message.type() === 'error') {
      consoleErrors.push(message.text());
    }
  });
  page.on('pageerror', (error) => consoleErrors.push(error.message));
  await page.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (event) => {
      (window as unknown as { __csp: string[] }).__csp ??= [];
      (window as unknown as { __csp: string[] }).__csp.push(`${event.violatedDirective} ${event.blockedURI}`);
    });
  });

  // The page loads without a token (static files), then asks for one.
  await page.goto(url);
  await expect(page.getByRole('heading', { name: /sign in/i })).toBeVisible();
  await page.getByLabel(/token/i).fill(token);
  await page.getByRole('button', { name: /sign in/i }).click();
  await expect(page.getByRole('heading', { name: 'Shifts' })).toBeVisible();

  // A shift enqueued on the queue side appears without a reload.
  const { id } = await post<{ id: string }>('/enqueue', { repo: 'owner/app', issue: 7 });
  const row = page.getByRole('link', { name: /owner\/app/ }).first();
  await expect(row).toBeVisible();
  const badge = page.locator('tbody tr', { hasText: 'owner/app' }).locator('.badge');
  await expect(badge).toHaveText('queued');

  // A state change on the queue side updates the row, again without a reload.
  await post('/claim');
  await expect(badge).not.toHaveText('queued');

  const transcript = ['<img src=x onerror="window.__pwned=1">', '<script>window.__pwned=1</script>', '<b>bold?</b>'].join('\n');
  await post('/finish', {
    id,
    transcript,
    summary: 'Added a greeting <i>file</i>.',
    prUrl: 'https://github.com/owner/app/pull/9',
  });
  await expect(badge).toHaveText('succeeded');

  // Detail: the transcript is text, never markup.
  await row.click();
  await expect(page.getByRole('heading', { name: /owner\/app/ })).toBeVisible();
  const pre = page.locator('pre.transcript');
  await expect(page.locator('pre.summary')).toHaveText('Added a greeting <i>file</i>.');
  await expect(pre).toContainText('<img src=x onerror="window.__pwned=1">');
  await expect(pre).toContainText('<script>window.__pwned=1</script>');
  expect(await page.locator('pre img, pre script, pre b, pre i').count()).toBe(0);
  expect(await page.evaluate(() => (window as unknown as { __pwned?: number }).__pwned)).toBeUndefined();
  await expect(page.getByRole('link', { name: /pull request|github/i }).first()).toHaveAttribute(
    'href',
    'https://github.com/owner/app/pull/9',
  );

  // Other pages load too (they make requests the CSP must allow).
  await page.getByRole('link', { name: /workbenches/i }).click();
  await expect(page.getByText('claude').first()).toBeVisible();
  await page.getByRole('link', { name: /health/i }).click();
  await expect(page.getByText(/ok|degraded/i).first()).toBeVisible();

  violations.push(...(await page.evaluate(() => (window as unknown as { __csp?: string[] }).__csp ?? [])));
  expect(violations, 'CSP violations').toEqual([]);
  expect(consoleErrors, 'console errors').toEqual([]);
});
