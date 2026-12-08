// Package awssecretsmanager is the "aws-secrets-manager" provider. Its module is
// separate from the core, so only a user of this provider takes AWS's SDK.
package awssecretsmanager

import (
	"context"
	"errors"
	"net/http"

	"github.com/aws/aws-sdk-go-v2/config"
	"github.com/aws/aws-sdk-go-v2/service/secretsmanager"
	"github.com/aws/aws-sdk-go-v2/service/secretsmanager/types"
	"github.com/aws/smithy-go"

	kleidouchos "github.com/native-sherlock/kleidouchos/go"
)

type store struct{ client *secretsmanager.Client }

func (s store) Get(ctx context.Context, name string, _ *kleidouchos.GetOptions) (*kleidouchos.Secret, error) {
	notFound := kleidouchos.Errorf(kleidouchos.NotFound, nil, "no secret %q", name)
	if name == "" {
		return nil, notFound
	}
	out, err := s.client.GetSecretValue(ctx, &secretsmanager.GetSecretValueInput{SecretId: &name})
	if err != nil {
		// The SDK's messages carry request details, so none is passed on.
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		var nf *types.ResourceNotFoundException
		var api smithy.APIError
		switch {
		case errors.As(err, &nf):
			return nil, notFound
		case errors.As(err, &api) && isNotFound(api.ErrorCode()):
			return nil, notFound
		case errors.As(err, &api) && isDenied(api.ErrorCode()):
			return nil, kleidouchos.Errorf(kleidouchos.Denied, err, "the store refused the caller")
		}
		return nil, kleidouchos.Errorf(kleidouchos.Unavailable, err, "the store could not be read")
	}
	if out.SecretString != nil {
		return kleidouchos.NewSecret([]byte(*out.SecretString)), nil
	}
	return kleidouchos.NewSecret(out.SecretBinary), nil
}

// isNotFound: a name the store does not accept, or a secret marked for deletion.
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
