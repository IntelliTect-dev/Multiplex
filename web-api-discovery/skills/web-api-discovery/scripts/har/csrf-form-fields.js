'use strict';

/**
 * csrf-form-fields.js -- the ONE list of urlencoded form-body fields that carry
 * a CSRF / XSRF token (issues #268, #280).
 *
 * Two consumers read it, and they must agree:
 *
 *   * har-policy.js appends it to the shipped `secretFields`, so the scrubber
 *     (sanitize-har.js) replaces the value -- in `postData.text` and in
 *     `postData.params[]` -- and both leak gates (verify-scrub.js and
 *     verify-har-reference.js) fail while one still carries a live value.
 *   * detect-auth.js recognises the same names to classify a capture as
 *     `cookie+csrf` (#268); it should import this list, not keep a copy.
 *
 * A second copy is how the token went unscrubbed: detect-auth learned the
 * names while the scrubber and the gate did not.
 *
 * Kept deliberately small. Each name is matched WHOLE and case-insensitively,
 * like every secret field, so an unrelated field such as `attr`, `format` or
 * `cat` never counts.
 *
 *   at                  - Google WIZ `batchexecute` XSRF token
 *   authenticity_token  - Rails
 *   csrfmiddlewaretoken - Django
 *   _csrf               - Express csurf, Spring Security
 *   csrf_token          - Flask-WTF and many PHP frameworks
 */
const CSRF_FORM_FIELD_NAMES = Object.freeze([
    'at', 'authenticity_token', 'csrfmiddlewaretoken', '_csrf', 'csrf_token',
]);

module.exports = { CSRF_FORM_FIELD_NAMES };
