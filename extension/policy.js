export function allowedPage(value) {
  try {
    const url = new URL(value);
    return url.protocol === "https:" &&
      (url.hostname === "bbc.com" || url.hostname === "www.bbc.com") &&
      !url.username && !url.password;
  } catch {
    return false;
  }
}

export function allowedCompanion(value) {
  try {
    const url = new URL(value);
    return !url.username && !url.password &&
      (url.protocol === "https:" ||
        (url.protocol === "http:" && url.hostname === "127.0.0.1"));
  } catch {
    return false;
  }
}

export function companionPattern(value) {
  const url = new URL(value);
  return `${url.protocol}//${url.hostname}/*`;
}
