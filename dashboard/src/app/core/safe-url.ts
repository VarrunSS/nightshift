/**
 * A pull request link is shown as a link only when it is an `https://github.com/` URL (no other scheme, host, port or
 * embedded credentials): the Gatekeeper is the one that produced it, but a link in a page is a place to be strict.
 * Returns the normalised URL, or null.
 */
export function safeGithubUrl(value: string | null | undefined): string | null {
  if (!value) {
    return null;
  }
  try {
    const url = new URL(value);
    if (
      url.protocol !== 'https:' ||
      url.hostname !== 'github.com' ||
      url.port !== '' ||
      url.username !== '' ||
      url.password !== ''
    ) {
      return null;
    }
    return url.href;
  } catch {
    return null;
  }
}
