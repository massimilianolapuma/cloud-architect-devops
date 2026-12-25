// Evaluates a ValidatingAdmissionPolicy on objects, without a cluster, with the code that the API server of
// Kubernetes 1.37 uses for it (k8s.io/apiserver 0.37.0): the same CEL environment, cost limits, match
// conditions, variables and messages. Not covered: the API server's own choice of requests by
// matchConstraints, the binding, the defaults that a CRD or a webhook adds, and what Argo CD really sends.
//
//	fence-eval <policy.yaml> <name> < cases.json     cases: [{object, old, user, params}]
package main

import (
	"bufio"
	"context"
	stdjson "encoding/json"
	"errors"
	"fmt"
	"io"
	"os"

	admissionv1 "k8s.io/api/admissionregistration/v1"
	"k8s.io/apimachinery/pkg/api/meta"
	metav1 "k8s.io/apimachinery/pkg/apis/meta/v1"
	"k8s.io/apimachinery/pkg/apis/meta/v1/unstructured"
	"k8s.io/apimachinery/pkg/runtime"
	"k8s.io/apimachinery/pkg/util/json"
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
	Old    map[string]any `json:"old"` // with it an UPDATE; alone a DELETE
	User   string         `json:"user"`
	Params map[string]any `json:"params"`
}

type answer struct {
	Matched    bool     `json:"matched"`
	Messages   []string `json:"messages"`   // why it is refused; empty: admitted
	Unreadable bool     `json:"unreadable"` // not an object of its kind
	Cost       int64    `json:"cost"`       // of the validations with their variables, in CEL's units
	Largest    int64    `json:"largest"`    // the dearest single validation
}

func must(err error) {
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}

func readPolicy(path, name string) *admissionv1.ValidatingAdmissionPolicy {
	f, err := os.Open(path)
	must(err)
	defer f.Close()
	r := yamlutil.NewYAMLReader(bufio.NewReader(f))
	for {
		doc, err := r.Read()
		if errors.Is(err, io.EOF) {
			must(errors.New("no such ValidatingAdmissionPolicy in the file"))
		}
		must(err)
		var p admissionv1.ValidatingAdmissionPolicy
		if yaml.Unmarshal(doc, &p) == nil && p.Kind == "ValidatingAdmissionPolicy" && p.Name == name {
			must(yaml.UnmarshalStrict(doc, &p))
			return &p
		}
	}
}

func main() {
	if len(os.Args) != 3 {
		must(errors.New("usage: fence-eval <policy.yaml> <name> < cases.json"))
	}
	// As the API server does it: plugin/policy/validating/plugin.go, compilePolicy.
	p := readPolicy(os.Args[1], os.Args[2])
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
	in, err := io.ReadAll(os.Stdin)
	must(err)
	must(json.Unmarshal(in, &cases)) // whole numbers as int64, as the API server has them
	ctx := context.Background()
	// The API server has a kind of its own as a typed object, with its defaults, and a CRD's as a map.
	typed := func(o *unstructured.Unstructured) (runtime.Object, error) {
		t, err := scheme.Scheme.New(o.GroupVersionKind())
		if err != nil {
			return o, nil
		}
		return t, runtime.DefaultUnstructuredConverter.FromUnstructured(o.Object, t)
	}
	answers := []answer{}
	for _, t := range cases {
		one := &unstructured.Unstructured{Object: t.Object}
		op := admission.Create
		if t.Object == nil {
			one, op = &unstructured.Unstructured{Object: t.Old}, admission.Delete
		} else if t.Old != nil {
			op = admission.Update
		}
		gvk := one.GroupVersionKind()
		gvr, _ := meta.UnsafeGuessKindToResource(gvk)
		ns := one.GetNamespace()
		if gvk.Kind == "Namespace" { // as the API server has it for a Namespace
			ns = one.GetName()
		}
		var now, old runtime.Object
		var unreadable, err error
		if t.Object != nil {
			now, unreadable = typed(&unstructured.Unstructured{Object: t.Object})
		}
		if t.Old != nil {
			old, err = typed(&unstructured.Unstructured{Object: t.Old})
			must(err)
		}
		if unreadable != nil { // the API server refuses it before it asks any policy
			answers = append(answers, answer{Matched: true, Unreadable: true, Messages: []string{unreadable.Error()}})
			continue
		}
		attr := &admission.VersionedAttributes{
			Attributes:         admission.NewAttributesRecord(now, old, gvk, ns, one.GetName(), gvr, "", op, nil, false, &user.DefaultInfo{Name: t.User}),
			VersionedKind:      gvk,
			VersionedObject:    admission.NewLazyObject(now),
			VersionedOldObject: admission.NewLazyObject(old),
		}
		// Two ways to hand a typed object to CEL are in 0.37: the policy has to give one answer in both.
		attr.VersionedObject.UseSchemalessTypeRef = os.Getenv("FENCE_SCHEMALESS") != ""
		attr.VersionedOldObject.UseSchemalessTypeRef = attr.VersionedObject.UseSchemalessTypeRef
		params := &unstructured.Unstructured{Object: t.Params}
		a := answer{Matched: matcher.Match(ctx, attr, params, nil).Matches, Messages: []string{}}
		for _, d := range validator.Validate(ctx, gvr, attr, params, nil, celconfig.RuntimeCELCostBudget, nil).Decisions {
			if d.Action != validating.ActionAdmit {
				a.Messages = append(a.Messages, d.Message)
			}
		}
		if a.Matched && os.Getenv("FENCE_COST") != "" {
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
	must(stdjson.NewEncoder(os.Stdout).Encode(answers))
}
