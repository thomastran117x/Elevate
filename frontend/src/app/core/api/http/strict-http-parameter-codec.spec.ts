import { StrictHttpParameterCodec, strictHttpParams } from './strict-http-parameter-codec';

describe('StrictHttpParameterCodec', () => {
  const codec = new StrictHttpParameterCodec();

  it('encodes the characters the default codec leaves alone', () => {
    expect(codec.encodeValue('Spam + phishing')).toBe('Spam%20%2B%20phishing');
    expect(codec.encodeKey('a=b&c')).toBe('a%3Db%26c');
  });

  it('decodes what it encodes', () => {
    expect(codec.decodeValue(codec.encodeValue('50% off; "deal" @ 10:00 + tax'))).toBe(
      '50% off; "deal" @ 10:00 + tax',
    );
    expect(codec.decodeKey(codec.encodeKey('reason+note'))).toBe('reason+note');
  });

  it('builds parameters that keep a plus sign intact', () => {
    expect(strictHttpParams({ reason: 'Spam + phishing' }).toString()).toBe(
      'reason=Spam%20%2B%20phishing',
    );
  });
});
