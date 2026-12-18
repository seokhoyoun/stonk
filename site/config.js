// The one place that says where the encrypted status file is (docs/dashboard.md).
// The server's publisher writes it to this repository, branch and path
// (/etc/stonk-status/status.env on the server must name the same ones).
export const STATUS_REPOSITORY = "seokhoyoun/stonk-status";
export const STATUS_BRANCH = "main";
export const STATUS_PATH = "status.enc.json";

// raw.githubusercontent.com serves a public repository's files with CORS open.
// It caches for up to about 5 minutes, which the freshness check allows for.
export const STATUS_URL = `https://raw.githubusercontent.com/${STATUS_REPOSITORY}/${STATUS_BRANCH}/${STATUS_PATH}`;
