{{/* Refuses a tenant file that is not the one the generator read: its id names the Application, its cluster is the destination. */}}
{{- define "tenant.check" -}}
{{- if ne .Values.id .Values.expectedId -}}
{{- fail (printf "tenant file id %q is not the id of this Application (%q)" .Values.id .Values.expectedId) -}}
{{- end -}}
{{- if ne .Values.cluster .Values.expectedCluster -}}
{{- fail (printf "tenant file cluster %q is not the destination of this Application (%q)" .Values.cluster .Values.expectedCluster) -}}
{{- end -}}
{{- if and .Values.move (ne .Values.tier "premium") -}}
{{- fail (printf "move %q needs tier premium: only the move from standard to premium is built" .Values.move) -}}
{{- end -}}
{{- if and (eq .Values.tier "premium") (not .Values.platform.apiServer.cidr) -}}
{{- fail "platform.apiServer.cidr is required for a premium tenant" -}}
{{- end -}}
{{- end -}}

{{- define "tenant.ns" -}}tenant-{{ .Values.id }}{{- end -}}

{{/* PostgreSQL database and role: tenant_<id>, hyphens to underscores (design D4). */}}
{{- define "tenant.db" -}}tenant_{{ .Values.id | replace "-" "_" }}{{- end -}}

{{- define "tenant.purge" -}}{{ if eq .Values.lifecycle "purge" }}true{{ end }}{{- end -}}

{{/*
Tier change from standard to premium (design D10), driven by tenant-manager as commits:
  move: standard-to-premium         copy: the source is kept and protected, its writes are
                                    frozen, the tenant's own cluster imports the database,
                                    the provisioning Job verifies the copy and switches the
                                    credential in OpenBao;
  move: standard-to-premium-retire  retire: the source loses its marks and is dropped;
  no move                           the source objects are no longer rendered and are pruned.
*/}}
{{- define "tenant.copy" -}}{{ if eq (.Values.move | default "") "standard-to-premium" }}true{{ end }}{{- end -}}
{{- define "tenant.retire" -}}{{ if eq (.Values.move | default "") "standard-to-premium-retire" }}true{{ end }}{{- end -}}
{{- define "tenant.hasSource" -}}{{ if or (include "tenant.copy" .) (include "tenant.retire" .) }}true{{ end }}{{- end -}}

{{- define "tenant.labels" -}}
tenant.cad/id: {{ .Values.id | quote }}
tenant.cad/tier: {{ .Values.tier | quote }}
app.kubernetes.io/part-of: tenant
{{- end -}}

{{/*
Annotations of a data-bearing object: its sync wave and, unless the tenant is being
purged or the object is the source of a finished tier change (`drop`), the protection
marks (design D9): Argo CD neither prunes it nor deletes it with the Application.
*/}}
{{- define "tenant.protected" -}}
argocd.argoproj.io/sync-wave: {{ .wave | quote }}
{{- if and (ne .root.Values.lifecycle "purge") (not .drop) }}
argocd.argoproj.io/sync-options: Prune=false,Delete=false
{{- end }}
{{- end -}}

{{- define "tenant.dbHost" -}}
{{- if eq .Values.tier "premium" -}}
tenant-{{ .Values.id }}-rw.tenant-{{ .Values.id }}.svc.cluster.local.
{{- else -}}
{{ .Values.platform.sharedDatabase.host }}
{{- end -}}
{{- end -}}

{{/* <namespace>/<name> of the Secret that holds the tenant role's credential. */}}
{{- define "tenant.credentialSecret" -}}
{{- if eq .Values.tier "premium" -}}
tenant-{{ .Values.id }}/tenant-{{ .Values.id }}-app
{{- else -}}
{{ .Values.platform.sharedDatabase.namespace }}/tenant-{{ .Values.id }}-db
{{- end -}}
{{- end -}}


{{/*
Eight hex digits of the tenant file's state (generation, tier, lifecycle, move): the Jobs are
named after it, so each new state gets a new Job and the Job of the old state is pruned.
*/}}
{{- define "tenant.stateDigest" -}}
{{- printf "%v/%s/%s/%s" .Values.generation .Values.tier .Values.lifecycle (.Values.move | default "none") | sha256sum | trunc 8 -}}
{{- end -}}

{{/* What the provisioning Jobs were rendered from; tenant-manager compares them with the registry. */}}
{{- define "tenant.jobLabels" -}}
tenant.cad/generation: {{ .Values.generation | quote }}
tenant.cad/lifecycle: {{ .Values.lifecycle | quote }}
tenant.cad/move: {{ .Values.move | default "none" | quote }}
{{- end -}}

{{/*
Pod template of a Job that touches only the tenant's database on the shared cluster, with the
tenant role's own credential: `freeze` (tier change) and `end-sessions` (purge, retire phase).
*/}}
{{- define "tenant.databaseJob" -}}
{{- $v := .root.Values -}}
{{- $prov := $v.platform.provisioning -}}
template:
  metadata:
    labels:
      {{- include "tenant.labels" .root | nindent 6 }}
      app.kubernetes.io/name: tenant-provisioner
  spec:
    serviceAccountName: {{ $prov.serviceAccount }}
    restartPolicy: Never
    securityContext:
      runAsNonRoot: true
      seccompProfile: {type: RuntimeDefault}
    containers:
      - name: {{ .mode }}
        image: {{ $prov.image }}
        imagePullPolicy: Never
        args:
          - --mode
          - {{ .mode }}
          - --tenant
          - {{ $v.id | quote }}
          - --credential-secret
          - {{ $v.platform.sharedDatabase.namespace }}/tenant-{{ $v.id }}-db
          - --db-host
          - {{ $v.platform.sharedDatabase.host }}
          - --db-name
          - {{ include "tenant.db" .root }}
        resources:
          {{- toYaml $prov.resources | nindent 10 }}
        securityContext:
          allowPrivilegeEscalation: false
          readOnlyRootFilesystem: true
          capabilities: {drop: [ALL]}
        volumeMounts:
          - {name: tmp, mountPath: /tmp}
    volumes:
      - {name: tmp, emptyDir: {sizeLimit: 16Mi}}
{{- end -}}
