const sec = require(process.argv[2] + '/server/security.cjs');
const { referenceDate, formatReference } = require(process.argv[2] + '/server/transaction-references.cjs');
(async () => {
  const hash = await sec.hashPassword('Testing-password-938!');
  const out = {
    hash,
    unicodeHash: await sec.hashPassword('pässwörd-ñ-₱-密码'),
    digest: sec.digest('hello'),
    code: sec.codeDigest('test-only-secret-0123456789abcdef', 'user@example.com', 'c0ffee00-0000-4000-8000-000000000000', '012345'),
    codeUnicode: sec.codeDigest('s'.repeat(40), 'ñ"\\ @example.com', 'id', '999999'),
    numbers: [0, -0, 1, 10, 12.5, 0.1, 1e21, 1e-7, 123456789012345680000, 1.5e300, 5e-324, 0.000001, -2.5, 100].map(n => [n, JSON.stringify(n)]),
    strings: ['plain', 'quote " back \\ slash', '\u0001\u001f\b\f\n\r\t', 'ñ ₱ 😀 <b>&\'', '  ', '\ud800 lone', 'x\udc00'].map(s => [s, JSON.stringify(s)]),
    trims: ['﻿ a  ', '\u0085x\u0085', '  y 　'].map(s => [s, s.trim()]),
    dates: ['2026-09-21T15:59:59.999Z', '2026-09-21T16:00:00.000Z', 'not a date', ''].map(d => [d, referenceDate(d)]),
    refs: [formatReference('REQ', '20260922', 1), formatReference('DON', '20260922', 1000)],
    emails: ['a@b.com', 'A@B.COM', 'a-b@gmail.com', 'a-b@GMAIL.com', 'a-b@example.com', 'a@b.org', 'a b@c.com', 'a@b.com\n', 'x@y.cım'].map(e => [e, sec.validEmail(e)]),
    phones: ['09171234567', '+639171234567', '0917123456', '+63917123456', '0917123456a', '09171234567\n', '٠٩١٧١٢٣٤٥٦٧'].map(p => [p, sec.validPhilippineMobile(p)]),
    passwords: ['12345678', ' 1234567 ', 'x'.repeat(128), 'x'.repeat(129), '        a       '].map(p => [p, sec.validPassword(p)]),
  };
  console.log(JSON.stringify(out));
})();
