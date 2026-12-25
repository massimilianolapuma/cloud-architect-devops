{{/* Refuses a tenant file that is not the one the generator read: its id names the Application, its cluster is the destination. */}}
{{- define "tenant.check" -}}
{{- if ne .Values.id .Values.expectedId -}}
{{- fail (printf "tenant file id %q is not the id of this Application (%q)" .Values.id .Values.expectedId) -}}
{{- end -}}
{{- if ne .Values.cluster .Values.expectedCluster -}}
{{- fail (printf "tenant file cluster %q is not the destination of this Application (%q)" .Values.cluster .Values.expectedCluster) -}}
{{- end -}}
{{- if and .Values.move (ne .Values.tier "premium") (not (include "tenant.hubMove" .)) -}}
{{- fail (printf "move %q needs tier premium: only the move from standard to premium is built" .Values.move) -}}
{{- end -}}
{{- include "tenant.checkHubMove" . -}}
{{- if and (eq .Values.tier "premium") (not .Values.platform.apiServer.cidr) -}}
{{- fail "platform.apiServer.cidr is required for a premium tenant" -}}
{{- end -}}
{{- with .Values.databaseServer -}}
{{- $own := printf "tenant-%s" $.Values.id -}}
{{- if not (or (eq . $own) (regexMatch (printf "^%s--[a-z0-9]{1,11}$" $own) .)) -}}
{{- fail (printf "databaseServer %q is not a server of this tenant: %s, or %s--<up to 11 letters and digits>" . $own $own) -}}
{{- end -}}
{{- if or (ne $.Values.tier "premium") $.Values.move -}}
{{- fail "databaseServer needs a premium tenant whose tier is not changing: a standard tenant is on the shared server" -}}
{{- end -}}
{{- end -}}
{{- if and .Values.platform.backup.objectStore (not .Values.platform.backup.storeNamespace) -}}
{{- fail "platform.backup.objectStore needs platform.backup.storeNamespace: the server could not reach its store" -}}
{{- end -}}
{{- end -}}

{{/*
Move of the tenant to another hub (design of provider-migration). `move` has the state: departing and
departed at the hub that it leaves; prepared, arriving and refused at the other one. After the acceptance
there is no state, and `arrivalChart` stays. `rehearsal` is a field of its own, because the target
rehearses while the tenant is arriving.
  hubMove   the state in the file, also at a purge
  moveState the same, empty at a purge: a purge is always the ordinary one
*/}}
{{- define "tenant.hubMove" -}}{{ if has .Values.move (list "departing" "departed" "prepared" "arriving" "refused") }}{{ .Values.move }}{{ end }}{{- end -}}
{{- define "tenant.moveState" -}}{{ if ne .Values.lifecycle "purge" }}{{ include "tenant.hubMove" . }}{{ end }}{{- end -}}

{{/* Before `arrival` is signed: nothing of the tenant exists here but the account of the move and its key pair. */}}
{{- define "tenant.prepared" -}}{{ if eq (include "tenant.moveState" .) "prepared" }}true{{ end }}{{- end -}}

{{- define "tenant.checkHubMove" -}}
{{- $move := include "tenant.hubMove" . -}}
{{- $v := .Values -}}
{{- if and (or $move $v.rehearsal) (ne $v.tier "standard") -}}
{{- fail "only a standard tenant moves to another hub: the move of a premium tenant is not built" -}}
{{- end -}}
{{- if and (eq $v.lifecycle "purge") (or $v.rehearsal (has $move (list "departing" "prepared" "arriving"))) -}}
{{- fail "no purge while the tenant is departing, prepared, arriving or rehearsed: the move ends first" -}}
{{- end -}}
{{- if and (eq $move "departing") (not $v.stop) -}}
{{- fail "`move: departing` needs `stop`, the number of this stop" -}}
{{- end -}}
{{- if and (eq $move "arriving") (not $v.arrivalChart) -}}
{{- fail "`move: arriving` needs `arrivalChart`, the digest of the product chart that the tenant runs at the source" -}}
{{- end -}}
{{- if and $v.copied (ne $move "arriving") -}}
{{- fail "`copied`, what the source's Job made in its stop, belongs to `move: arriving` and only to it" -}}
{{- end -}}
{{- if $v.rehearsal -}}
{{- if eq $move "arriving" -}}
{{- if not (and $v.rehearsal.result $v.rehearsal.generation) -}}
{{- fail "`rehearsal` at the target needs result, generation and stop, as the source's Job gave them" -}}
{{- end -}}
{{- if eq $v.rehearsal.result (dig "result" "" ($v.copied | default dict)) -}}
{{- fail "`rehearsal` and `copied` name the same result: a rehearsal never serves a departure" -}}
{{- end -}}
{{- else if or $v.move (ne $v.lifecycle "active") -}}
{{- fail "a rehearsal is for a tenant that is ready, at the source, or arriving, at the target" -}}
{{- else if or $v.rehearsal.result $v.rehearsal.generation -}}
{{- fail "`rehearsal` at the source has a number only: its Job makes the result" -}}
{{- end -}}
{{- end -}}
{{- if and (not $v.arrival) (or (eq $move "departing") (and $v.rehearsal (not $move))) -}}
{{- fail "the source needs `arrival`: generation and public key out of the target's signed record" -}}
{{- end -}}
{{- if and (include "tenant.moveAccount" .) (ne $move "prepared") (not $v.platform.sharedDatabase.caConfigMap) -}}
{{- fail "a move needs platform.sharedDatabase.caConfigMap: its Job checks who the database server is" -}}
{{- end -}}
{{- end -}}

{{/* What the server's certificate is checked with. Only for connections to the shared server. */}}
{{- define "tenant.caFile" -}}/etc/cad/database-ca/ca.crt{{- end -}}
{{- define "tenant.caMount" -}}- {name: database-ca, mountPath: /etc/cad/database-ca, readOnly: true}{{- end -}}
{{- define "tenant.caVolume" -}}- {name: database-ca, configMap: {name: {{ .Values.platform.sharedDatabase.caConfigMap }}, items: [{key: ca.crt, path: ca.crt}]}}{{- end -}}

{{/* The states in which the account of the move exists: departing, arriving (also only prepared), rehearsal. */}}
{{- define "tenant.moveAccount" -}}
{{- if or (has (include "tenant.moveState" .) (list "departing" "prepared" "arriving")) .Values.rehearsal }}true{{ end }}
{{- end -}}

{{/* The rehearsal at the target: the copy, its key and its closed namespace are there. */}}
{{- define "tenant.copyHere" -}}{{ if and .Values.rehearsal (eq (include "tenant.moveState" .) "arriving") }}true{{ end }}{{- end -}}
{{- define "tenant.closedNs" -}}tenant-{{ .Values.id }}--rehearsal{{- end -}}

{{/* The product may run: its credential is delivered only then. */}}
{{- define "tenant.open" -}}{{ if and (eq .Values.lifecycle "active") (not (include "tenant.moveState" .)) }}true{{ end }}{{- end -}}

{{/*
The tenant has one login, which the Jobs use too. From `active` to `departing` nothing of the role may
change: the operator would set the old password again (CloudNativePG applies a role when its specification
changes). `departed` and `refused` close it.
*/}}
{{- define "tenant.login" -}}
{{- if include "tenant.moveAccount" . }}true
{{- else if include "tenant.moveState" . }}false
{{- else }}{{ ne .Values.lifecycle "suspended" }}
{{- end -}}
{{- end -}}

{{/*
Provisioning Job without a login to the database: it deletes what the move left in OpenBao, for a tenant
that is refused, or accepted and closed. An open tenant's ordinary provisioning Job does it.
*/}}
{{- define "tenant.endMove" -}}
{{- if or (eq (include "tenant.moveState" .) "refused") (and .Values.arrivalChart (not .Values.move) (not .Values.rehearsal) (eq .Values.lifecycle "suspended")) }}true{{ end }}
{{- end -}}

{{- define "tenant.ns" -}}tenant-{{ .Values.id }}{{- end -}}

{{/* PostgreSQL database and role: tenant_<id>, hyphens to underscores (design D4). */}}
{{- define "tenant.db" -}}tenant_{{ .Values.id | replace "-" "_" }}{{- end -}}

{{/*
The premium tenant's CloudNativePG cluster: tenant-<id>, or the one that a recovery made and the tenant
file names in `databaseServer` (tenant-<id>--<incident>, reference/tenant-recovery).
*/}}
{{- define "tenant.server" -}}{{ .Values.databaseServer | default (printf "tenant-%s" .Values.id) }}{{- end -}}
{{- define "tenant.recovered" -}}{{ if ne (include "tenant.server" .) (printf "tenant-%s" .Values.id) }}true{{ end }}{{- end -}}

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
{{ include "tenant.server" . }}-rw.tenant-{{ .Values.id }}.svc.cluster.local.
{{- else -}}
{{ .Values.platform.sharedDatabase.host }}
{{- end -}}
{{- end -}}

{{/* <namespace>/<name> of the Secret that holds the tenant role's credential. */}}
{{- define "tenant.credentialSecret" -}}
{{- if eq .Values.tier "premium" -}}
tenant-{{ .Values.id }}/{{ include "tenant.server" . }}-app
{{- else -}}
{{ .Values.platform.sharedDatabase.namespace }}/tenant-{{ .Values.id }}-db
{{- end -}}
{{- end -}}


{{/*
Eight hex digits of the tenant file's state (generation, tier, lifecycle, move, and the server when a
recovery made it): the Jobs are
named after it, so each new state gets a new Job and the Job of the old state is pruned.
During a move to another hub the lifecycle is left out: a suspension ordered during the stop must not start
the provisioning Job again, which would find the password changed. A new stop is a new state, and so are
the beginning and the end of a rehearsal at the target. What changes the Jobs' template has to be in here,
because a Job cannot be changed: the file with the CA is.
*/}}
{{- define "tenant.stateDigest" -}}
{{- $server := ternary (printf "/%s" (include "tenant.server" .)) "" (eq (include "tenant.recovered" .) "true") -}}
{{- $moving := include "tenant.moveState" . -}}
{{- $life := ternary "moving" .Values.lifecycle (ne $moving "") -}}
{{- $step := printf "%s%s%s" (ternary (printf "/stop-%v" .Values.stop) "" (not (empty .Values.stop))) (ternary "/ca" "" (not (empty .Values.platform.sharedDatabase.caConfigMap))) (ternary "/rehearsal" "" (eq (include "tenant.copyHere" .) "true")) -}}
{{- printf "%v/%s/%s/%s%s%s" .Values.generation .Values.tier $life (.Values.move | default "none") $server $step | sha256sum | trunc 8 -}}
{{- end -}}

{{/* What the provisioning Jobs were rendered from; tenant-manager compares them with the registry. */}}
{{- define "tenant.jobLabels" -}}
tenant.cad/generation: {{ .Values.generation | quote }}
tenant.cad/lifecycle: {{ .Values.lifecycle | quote }}
tenant.cad/move: {{ .Values.move | default "none" | quote }}
{{- with .Values.stop }}
tenant.cad/stop: {{ . | quote }}
{{- end }}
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
          {{- if $v.platform.sharedDatabase.caConfigMap }}
          - --ca-file
          - {{ include "tenant.caFile" .root }}
          {{- end }}
        resources:
          {{- toYaml $prov.resources | nindent 10 }}
        securityContext:
          allowPrivilegeEscalation: false
          readOnlyRootFilesystem: true
          capabilities: {drop: [ALL]}
        volumeMounts:
          - {name: tmp, mountPath: /tmp}
          {{- if $v.platform.sharedDatabase.caConfigMap }}
          {{- include "tenant.caMount" .root | nindent 10 }}
          {{- end }}
    volumes:
      - {name: tmp, emptyDir: {sizeLimit: 16Mi}}
      {{- if $v.platform.sharedDatabase.caConfigMap }}
      {{- include "tenant.caVolume" .root | nindent 6 }}
      {{- end }}
{{- end -}}
