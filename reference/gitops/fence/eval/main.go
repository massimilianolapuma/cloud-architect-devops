// Evaluates a ValidatingAdmissionPolicy on objects, without a cluster, with the code that the API server of
// Kubernetes 1.37 uses for it (k8s.io/apiserver 0.37.0): the same CEL environment, cost limits, match
// conditions, variables and messages. Not covered: the API server's own choice of requests by
// matchConstraints, the binding, the defaults that a CRD or a webhook adds, and what Argo CD really sends.
//
//	fence-eval <policy.yaml> < cases.json     cases: [{object, user, params}]
package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"

	admissionv1 "k8s.io/api/admissionregistration/v1"
	"k8s.io/apimachinery/pkg/api/meta"
	metav1 "k8s.io/apimachinery/pkg/apis/meta/v1"
	"k8s.io/apimachinery/pkg/apis/meta/v1/unstructured"
	"k8s.io/apimachinery/pkg/runtime"
	yamlutil "k8s.io/apimachinery/pkg/util/yaml"
	"k8s.io/apiserver/pkg/admission"
	"k8s.io/apiserver/pkg/admission/plugin/cel"
	"k8s.io/apiserver/pkg/admission/plugin/policy/validating"
	"k8s.io/apiserver/pkg/admission/plugin/webhook/matchconditions"
	celconfig "k8s.io/apiserver/pkg/apis/cel"
	"k8s.io/apiserver/pkg/authentication/user"
	"k8s.io/apiserver/pkg/cel/environment"
	"k8s.io/client-go/kubernetes/scheme"
	"sigs.k8s.io/yaml"
)

type testCase struct {
	Object map[string]any `json:"object"`
	User   string         `json:"user"`
	Params map[string]any `json:"params"`
}

type answer struct {
	Matched  bool     `json:"matched"`
	Messages []string `json:"messages"` // why it is refused; empty: admitted
	Cost     int64    `json:"cost"`     // of the validations with their variables, in CEL's units
	Largest  int64    `json:"largest"`  // the dearest single validation
}

func must(err error) {
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func readPolicy(path string) *admissionv1.ValidatingAdmissionPolicy {
	f, err := os.Open(path)
	must(err)
	defer f.Close()
	r := yamlutil.NewYAMLReader(bufio.NewReader(f))
	for {
		doc, err := r.Read()
		if errors.Is(err, io.EOF) {
			must(errors.New("no ValidatingAdmissionPolicy in the file"))
		}
		must(err)
		var p admissionv1.ValidatingAdmissionPolicy
		if yaml.Unmarshal(doc, &p) == nil && p.Kind == "ValidatingAdmissionPolicy" {
			must(yaml.UnmarshalStrict(doc, &p))
			return &p
		}
	}
}

func main() {
	if len(os.Args) != 2 {
		must(errors.New("usage: fence-eval <policy.yaml> < cases.json"))
	}
	// As the API server does it: plugin/policy/validating/plugin.go, compilePolicy.
	p := readPolicy(os.Args[1])
	c, err := cel.NewCompositedCompiler(environment.MustBaseEnvSet(environment.DefaultCompatibilityVersion()))
	must(err)
	opts := cel.OptionalVariableDeclarations{HasParams: p.Spec.ParamKind != nil, HasAuthorizer: true}
	for _, v := range p.Spec.Variables {
		if r := c.CompileAndStoreVariable(&validating.Variable{Name: v.Name, Expression: v.Expression}, opts, environment.NewExpressions); r.Error != nil {
			must(fmt.Errorf("variable %s: %s", v.Name, r.Error))
		}
	}
	var rules, conditions []cel.ExpressionAccessor
	for i := range p.Spec.MatchConditions {
		conditions = append(conditions, (*matchconditions.MatchCondition)(&p.Spec.MatchConditions[i]))
	}
	for _, v := range p.Spec.Validations {
		rules = append(rules, &validating.ValidationCondition{Expression: v.Expression, Message: v.Message, Reason: v.Reason})
	}
	validations := c.CompileCondition(rules, opts, environment.NewExpressions)
	matching := c.CompileCondition(conditions, opts, environment.NewExpressions)
	must(errors.Join(append(validations.CompilationErrors(), matching.CompilationErrors()...)...))
	matcher := matchconditions.NewMatcher(matching, p.Spec.FailurePolicy, "policy", "validate", p.Name)
	none := c.CompileCondition(nil, opts, environment.NewExpressions)
	validator := validating.NewValidator(validations, matcher, none, none, p.Spec.FailurePolicy, nil)
	var alone []cel.ConditionEvaluator
	for i := range rules {
		alone = append(alone, c.CompileCondition(rules[i:i+1], opts, environment.NewExpressions))
	}

	var cases []testCase
	must(json.NewDecoder(os.Stdin).Decode(&cases))
	ctx := context.Background()
	// The API server has a kind of its own as a typed object, with its defaults, and a CRD's as a map.
	typed := func(o *unstructured.Unstructured) runtime.Object {
		t, err := scheme.Scheme.New(o.GroupVersionKind())
		if err != nil {
			return o
		}
		must(runtime.DefaultUnstructuredConverter.FromUnstructured(o.Object, t))
		scheme.Scheme.Default(t)
		return t
	}
	answers := []answer{}
	for _, t := range cases {
		o := &unstructured.Unstructured{Object: t.Object}
		gvk := o.GroupVersionKind()
		gvr, _ := meta.UnsafeGuessKindToResource(gvk)
		ns := o.GetNamespace()
		if gvk.Kind == "Namespace" { // as the API server has it for a Namespace
			ns = o.GetName()
		}
		attr := &admission.VersionedAttributes{
			Attributes:      admission.NewAttributesRecord(typed(o), nil, gvk, ns, o.GetName(), gvr, "", admission.Create, nil, false, &user.DefaultInfo{Name: t.User}),
			VersionedKind:   gvk,
			VersionedObject: admission.NewLazyObject(typed(o)),
		}
		// Two ways to hand a typed object to CEL are in 0.37: the policy has to give one answer in both.
		attr.VersionedObject.UseSchemalessTypeRef = os.Getenv("FENCE_SCHEMALESS") != ""
		params := &unstructured.Unstructured{Object: t.Params}
		a := answer{Matched: matcher.Match(ctx, attr, params, nil).Matches, Messages: []string{}}
		for _, d := range validator.Validate(ctx, gvr, attr, params, nil, celconfig.RuntimeCELCostBudget, nil).Decisions {
			if d.Action != validating.ActionAdmit {
				a.Messages = append(a.Messages, d.Message)
			}
		}
		if a.Matched {
			request := cel.CreateAdmissionRequest(attr, metav1.GroupVersionResource(gvr), metav1.GroupVersionKind(gvk))
			in := cel.OptionalVariableBindings{VersionedParams: params}
			_, left, err := validations.ForInput(ctx, attr, request, in, nil, celconfig.RuntimeCELCostBudget)
			must(err)
			a.Cost = celconfig.RuntimeCELCostBudget - left
			for _, one := range alone {
				_, left, err := one.ForInput(ctx, attr, request, in, nil, celconfig.RuntimeCELCostBudget)
				must(err)
				a.Largest = max(a.Largest, celconfig.RuntimeCELCostBudget-left)
			}
		}
		answers = append(answers, a)
	}
	must(json.NewEncoder(os.Stdout).Encode(answers))
}
