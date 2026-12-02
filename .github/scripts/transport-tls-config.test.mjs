// PRIM's verified TLS requirements must survive clean and incremental builds.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';

const REQUIRED = ['MBEDTLS_SSL_PROTO_TLS1_3', 'MBEDTLS_SSL_TLS1_3_KEXM_EPHEMERAL', 'MBEDTLS_CERTIFICATE_BUNDLE',
  'MBEDTLS_CERTIFICATE_BUNDLE_DEFAULT_FULL', 'MBEDTLS_CERTIFICATE_BUNDLE_CROSS_SIGNED_VERIFY'];
const FORBIDDEN = ['MBEDTLS_ALLOW_WEAK_CERTIFICATE_VERIFICATION', 'ESP_TLS_INSECURE', 'ESP_TLS_SKIP_SERVER_CERT_VERIFY',
  'MBEDTLS_CERTIFICATE_BUNDLE_DEPRECATED_LIST'];

test('existing and clean builds support PRIM', () => {
  for (const name of ['sdkconfig', 'sdkconfig.defaults']) {
    const lines = new Set(readFileSync(new URL(`../../firmware/${name}`, import.meta.url), 'utf8').split(/\r\n|\r|\n/));
    for (const flag of REQUIRED) assert.ok(lines.has(`CONFIG_${flag}=y`), `${name}: ${flag}`);
    for (const flag of FORBIDDEN) assert.ok(!lines.has(`CONFIG_${flag}=y`), `${name}: ${flag}`);
  }
});
