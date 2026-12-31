{{- define "tr.checked" -}}
{{- if or (not .Values.id) (ne .Values.id .Values.expectedId) -}}
{{- fail (printf "tenant file id %q is not its file name %q" .Values.id .Values.expectedId) -}}
{{- end -}}
{{- if not (regexMatch "^r[0-9]+$" (toString .Values.release)) -}}
{{- fail (printf "release %q is not r<number>" (toString .Values.release)) -}}
{{- end -}}
{{- end -}}

{{- define "tr.podSecurity" -}}
automountServiceAccountToken: false
terminationGracePeriodSeconds: 2
securityContext:
  runAsNonRoot: true
  runAsUser: 65534
  runAsGroup: 65534
  seccompProfile: {type: RuntimeDefault}
{{- end -}}

{{- define "tr.containerSecurity" -}}
securityContext:
  allowPrivilegeEscalation: false
  readOnlyRootFilesystem: true
  capabilities: {drop: [ALL]}
{{- end -}}
