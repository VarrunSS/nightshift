import { safeGithubUrl } from './safe-url';

describe('safeGithubUrl', () => {
  it('accepts an https github.com URL', () => {
    expect(safeGithubUrl('https://github.com/owner/app/pull/7')).toBe('https://github.com/owner/app/pull/7');
  });

  it.each([
    null,
    undefined,
    '',
    'http://github.com/owner/app/pull/7',
    'javascript:alert(1)',
    'data:text/html,<script>alert(1)</script>',
    'https://github.com.evil.example/owner/app/pull/7',
    'https://evil.example/github.com/owner/app',
    'https://github.com@evil.example/owner/app',
    'https://user:pass@github.com/owner/app',
    'https://github.com:8443/owner/app',
    'https://gist.github.com/x',
    '//github.com/owner/app',
    'not a url',
  ])('refuses %s', (value) => {
    expect(safeGithubUrl(value)).toBeNull();
  });
});
