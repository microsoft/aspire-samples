package main

import (
	"slices"
	"testing"
)

func TestChangedFieldsComparesRulesStructurally(t *testing.T) {
	rule := func(values ...string) []TargetingRule {
		return []TargetingRule{{Attribute: "country", Values: values, Variant: "on"}}
	}
	tests := []struct {
		name          string
		before, after []TargetingRule
		want          []string
	}{
		// Both format as "[{country [US CA] on}]" with fmt.Sprint, but they match different shoppers.
		{"one value with a space becomes two values", rule("US CA"), rule("US", "CA"), []string{"rules"}},
		{"same rules in new slices", rule("US", "CA"), rule("US", "CA"), nil},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := changedFields(Flag{Rules: tt.before}, Flag{Rules: tt.after}); !slices.Equal(got, tt.want) {
				t.Errorf("changedFields() = %v, want %v", got, tt.want)
			}
		})
	}
}
