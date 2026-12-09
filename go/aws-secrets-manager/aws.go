// Package awssecretsmanager is the "aws-secrets-manager" provider: it reads,
// writes, deletes and lists secrets in AWS Secrets Manager, and reads the
// previous value from the stage AWSPREVIOUS. Its module is
// separate from the core, so only a user of this provider takes AWS's SDK.
package awssecretsmanager

import (
	"context"
	"errors"
	"net/http"
	"strings"
	"unicode/utf8"

	"github.com/aws/aws-sdk-go-v2/aws"
	"github.com/aws/aws-sdk-go-v2/config"
	"github.com/aws/aws-sdk-go-v2/service/secretsmanager"
	"github.com/aws/aws-sdk-go-v2/service/secretsmanager/types"
	"github.com/aws/smithy-go"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

type store struct{ client *secretsmanager.Client }

func (s store) Get(ctx context.Context, name string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	return s.get(ctx, name, nil)
}

// GetPrevious reads the version staged AWSPREVIOUS, which each PutSecretValue moves.
func (s store) GetPrevious(ctx context.Context, name string) (*kleidouchos.Secret, error) {
	return s.get(ctx, name, aws.String("AWSPREVIOUS"))
}

// get reads the version of name at stage, or AWS's current one when stage is nil.
func (s store) get(ctx context.Context, name string, stage *string) (*kleidouchos.Secret, error) {
	if name == "" {
		return nil, noSecret(name)
	}
	out, err := s.client.GetSecretValue(ctx, &secretsmanager.GetSecretValueInput{SecretId: &name, VersionStage: stage})
	if err != nil {
		return nil, failed(ctx, err, name)
	}
	if out.SecretString != nil {
		return kleidouchos.NewSecret([]byte(*out.SecretString)), nil
	}
	return kleidouchos.NewSecret(out.SecretBinary), nil
}

// maxValue is the most bytes AWS holds in a secret's value.
const maxValue = 65536

// Set puts value as a new version of name, creating the secret when it is
// missing and restoring it first when it is awaiting deletion. Valid UTF-8 goes
// as SecretString, anything else as SecretBinary.
func (s store) Set(ctx context.Context, name string, value []byte) error {
	if len(value) > maxValue {
		return kleidouchos.Errorf(kleidouchos.InvalidValue, nil, "the value is over %d bytes, more than AWS holds", maxValue)
	}
	put := &secretsmanager.PutSecretValueInput{SecretId: &name}
	create := &secretsmanager.CreateSecretInput{Name: &name}
	if utf8.Valid(value) {
		str := aws.String(string(value))
		put.SecretString, create.SecretString = str, str
	} else {
		put.SecretBinary, create.SecretBinary = value, value
	}
	_, err := s.client.PutSecretValue(ctx, put)
	switch code(err) {
	case "ResourceNotFoundException":
		_, err = s.client.CreateSecret(ctx, create)
		if code(err) == "ResourceExistsException" { // a concurrent set created it first
			_, err = s.client.PutSecretValue(ctx, put)
		}
	case "InvalidRequestException":
		if s.awaitingDeletion(ctx, name) {
			if _, err = s.client.RestoreSecret(ctx, &secretsmanager.RestoreSecretInput{SecretId: &name}); err == nil {
				_, err = s.client.PutSecretValue(ctx, put)
			}
		}
	}
	if code(err) == "InvalidRequestException" { // not awaiting deletion: AWS refused for a reason of its own
		return failed(ctx, err, "")
	}
	if err != nil {
		return failed(ctx, err, name)
	}
	return nil
}

// Delete schedules name for deletion with AWS's default recovery window. A
// secret that is missing, or already awaiting deletion, is not an error.
func (s store) Delete(ctx context.Context, name string) error {
	_, err := s.client.DeleteSecret(ctx, &secretsmanager.DeleteSecretInput{SecretId: &name})
	switch c := code(err); {
	case err == nil, c == "ResourceNotFoundException":
		return nil
	case c == "InvalidRequestException":
		if s.awaitingDeletion(ctx, name) {
			return nil
		}
		return failed(ctx, err, "") // AWS refused for a reason of its own
	}
	return failed(ctx, err, name)
}

// nameChars are the only characters an AWS name holds.
const nameChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789/_+=.@-"

// List returns the names AWS's name filter matches, from every page. The filter
// ignores case, so the Client checks the prefix again.
func (s store) List(ctx context.Context, prefix string) ([]string, error) {
	in := &secretsmanager.ListSecretsInput{}
	switch {
	case len(prefix) > 512 || strings.Trim(prefix, nameChars) != "": // no AWS name begins with it; a leading "!" would negate the filter
		return nil, nil
	case prefix != "":
		in.Filters = []types.Filter{{Key: types.FilterNameStringTypeName, Values: []string{prefix}}}
	}
	var names []string
	for p := secretsmanager.NewListSecretsPaginator(s.client, in, func(o *secretsmanager.ListSecretsPaginatorOptions) { o.Limit = 100 }); p.HasMorePages(); {
		page, err := p.NextPage(ctx)
		if err != nil {
			return nil, failed(ctx, err, "")
		}
		for _, sec := range page.SecretList {
			names = append(names, aws.ToString(sec.Name))
		}
	}
	return names, nil
}

// awaitingDeletion reports whether AWS shows name as a secret awaiting deletion.
func (s store) awaitingDeletion(ctx context.Context, name string) bool {
	out, err := s.client.DescribeSecret(ctx, &secretsmanager.DescribeSecretInput{SecretId: &name})
	return err == nil && out.DeletedDate != nil
}

// failed maps an SDK error: a stopped call ends with the context's error, a code
// meaning no such secret is not_found, a refusal is denied, and anything else
// unavailable. With name "", for list or a refusal that is not about the name,
// no code is not_found. The SDK's messages carry request details, so none is passed on.
func failed(ctx context.Context, err error, name string) error {
	switch c := code(err); {
	case ctx.Err() != nil:
		return ctx.Err()
	case name != "" && isNotFound(c):
		return noSecret(name)
	case isDenied(c):
		return kleidouchos.Errorf(kleidouchos.Denied, err, "the store refused the caller")
	}
	return kleidouchos.Errorf(kleidouchos.Unavailable, err, "the store could not be reached, or answered with an error")
}

// code is err's AWS error code, or "" for none.
func code(err error) string {
	var api smithy.APIError
	if errors.As(err, &api) {
		return api.ErrorCode()
	}
	return ""
}

func noSecret(name string) error {
	return kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
}

// isNotFound: a name the store does not accept, or, for get, a secret marked for deletion.
func isNotFound(code string) bool {
	switch code {
	case "ResourceNotFoundException", "InvalidParameterException", "ValidationException", "InvalidRequestException":
		return true
	}
	return false
}

func isDenied(code string) bool {
	switch code {
	case "AccessDeniedException", "UnrecognizedClientException", "InvalidSignatureException", "ExpiredTokenException", "InvalidClientTokenId":
		return true
	}
	return false
}

// The setting "region" is optional (by default the SDK's own, AWS_REGION), and so
// is "httpClient", an *http.Client. The SDK's other settings, such as
// AWS_ENDPOINT_URL and AWS_CA_BUNDLE, apply as they do for any SDK client.
func init() {
	kleidouchos.Register("aws-secrets-manager", func(ctx context.Context, cfg kleidouchos.Config) (kleidouchos.Store, error) {
		region, err := cfg.String("region")
		if err != nil {
			return nil, err
		}
		var opts []func(*config.LoadOptions) error
		if region != "" {
			opts = append(opts, config.WithRegion(region))
		}
		if v, ok := cfg["httpClient"]; ok && v != nil {
			c, ok := v.(*http.Client)
			if !ok || c == nil {
				return nil, kleidouchos.Errorf(kleidouchos.InvalidConfig, nil, `setting "httpClient" must be an *http.Client`)
			}
			opts = append(opts, config.WithHTTPClient(c))
		}
		awsCfg, err := config.LoadDefaultConfig(ctx, opts...)
		if err != nil {
			return nil, kleidouchos.Errorf(kleidouchos.InvalidConfig, err, "the AWS settings cannot be loaded")
		}
		return store{secretsmanager.NewFromConfig(awsCfg)}, nil
	})
}
