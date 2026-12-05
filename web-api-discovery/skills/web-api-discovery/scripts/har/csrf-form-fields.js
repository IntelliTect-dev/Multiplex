'use strict';

/**
 * csrf-form-fields.js -- the ONE list of urlencoded form-body fields that carry
 * a CSRF / XSRF token (issues #268, #280).
 *
 * Its readers must agree, and a second copy is how they stopped agreeing:
 * detect-auth.js learned these names while the scrubber and the gates did not,
 * so a batchexecute `at` token was classified and then shipped.
 *
 *   * detect-auth.js reads the whole list to classify a capture as
 *     `cookie+csrf`.
 *   * har-policy.js appends the GENERAL names to the shipped `secretFields`,
 *     so the scrub and both gates treat them like any other secret name,
 *     wherever they appear.
 *   * har-policy.js carries the FORM-BODY-ONLY names as `formSecretFields`:
 *     secret only as a field of a urlencoded REQUEST body (`postData.text`
 *     declared `application/x-www-form-urlencoded`, and `postData.params[]`).
 *     `at` is a common English word and a common JSON key (`"at": <time>`), so
 *     treating it as a secret name everywhere replaced timestamps, swept them
 *     from the rest of the capture, remembered them as credentials and
 *     rewrote `this.at=` in script text.
 *
 * Each name is matched WHOLE and case-insensitively, so `attr`, `format` or
 * `cat` never counts.
 *
 *   at                  - Google WIZ `batchexecute` XSRF token (form body only)
 *   authenticity_token  - Rails
 *   csrfmiddlewaretoken - Django
 *   _csrf               - Express csurf, Spring Security
 *   csrf_token          - Flask-WTF and many PHP frameworks
 */
const FORM_BODY_ONLY_FIELD_NAMES = Object.freeze(['at']);

const CSRF_FORM_FIELD_NAMES = Object.freeze([
    ...FORM_BODY_ONLY_FIELD_NAMES,
    'authenticity_token', 'csrfmiddlewaretoken', '_csrf', 'csrf_token',
]);

/** The names that are secret wherever they appear. */
const GENERAL_CSRF_FIELD_NAMES = Object.freeze(
    CSRF_FORM_FIELD_NAMES.filter((n) => !FORM_BODY_ONLY_FIELD_NAMES.includes(n)));

module.exports = { CSRF_FORM_FIELD_NAMES, FORM_BODY_ONLY_FIELD_NAMES, GENERAL_CSRF_FIELD_NAMES };
