// The browser test API is bound to loopback. Daily development uses HTTPS.
module.exports = { '/api/**': { target: 'http://127.0.0.1:5080' } };
