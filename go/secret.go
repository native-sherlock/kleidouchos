package kleidouchos

import "encoding/json"

// Secret is a value read from a store.
type Secret struct{ value []byte }

// NewSecret is for providers.
func NewSecret(value []byte) *Secret { return &Secret{value} }

// Bytes returns the value as stored.
func (s *Secret) Bytes() []byte { return s.value }

// Fields returns the value as a map of strings: it must be a JSON object whose
// fields are all strings, else the error is invalid_value, never an empty map.
func (s *Secret) Fields() (map[string]string, error) {
	// The cause is dropped on purpose: decoding errors can quote the value.
	invalid := Errorf(InvalidValue, nil, "the value is not an object of strings")
	var raw map[string]any // not map[string]string: that turns a null field into ""
	if err := json.Unmarshal(s.value, &raw); err != nil || raw == nil {
		return nil, invalid
	}
	m := make(map[string]string, len(raw))
	for k, v := range raw {
		str, ok := v.(string)
		if !ok {
			return nil, invalid
		}
		m[k] = str
	}
	return m, nil
}

// String and GoString keep the value out of logs.
func (s *Secret) String() string   { return "Secret(redacted)" }
func (s *Secret) GoString() string { return "Secret(redacted)" }
