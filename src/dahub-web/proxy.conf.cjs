const https = require('node:https');
const { readFileSync } = require('node:fs');

const localCertificate = process.env.DAHUB_LOCAL_API_CERT;
const servername = process.env.DAHUB_TLS_SERVER_NAME || 'localhost';

module.exports = {
  '/api/**': {
    target: 'https://localhost:5081',
    changeOrigin: false,
    secure: true,
    // Verify the development certificate against the configured server name.
    agent: new https.Agent({
      servername,
      ca: localCertificate ? readFileSync(localCertificate) : undefined,
    }),
  },
};
