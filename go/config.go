package kleidouchos

// Config is plain data, as decoded from JSON: "provider" picks the provider and
// the other settings are the provider's own. A provider may also take values
// that only code can give, such as a func or an *http.Client.
type Config map[string]any

// String returns the setting key, "" when it is absent or null, and an
// invalid_config error when it is not a string.
func (c Config) String(key string) (string, error) {
	v, ok := c[key]
	if !ok || v == nil {
		return "", nil
	}
	s, ok := v.(string)
	if !ok {
		return "", Errorf(InvalidConfig, nil, "setting %q must be a string", key)
	}
	return s, nil
}

// Map returns the setting key as an object, nil when absent or null, and an
// invalid_config error when it is anything else.
func (c Config) Map(key string) (map[string]any, error) {
	v, ok := c[key]
	if !ok || v == nil {
		return nil, nil
	}
	m, ok := v.(map[string]any)
	if !ok {
		return nil, Errorf(InvalidConfig, nil, "setting %q must be an object", key)
	}
	return m, nil
}
