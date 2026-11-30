param(
    [Parameter(Mandatory=$true)][string]$SourceDll,
    [Parameter(Mandatory=$true)][string]$WorkbenchDll,
    [Parameter(Mandatory=$true)][string]$BundleDir,
    [Parameter(Mandatory=$true)][string]$DestinationDll,
    [string]$CecilDll = (Join-Path $PSScriptRoot "Mono.Cecil.dll")
)
$ErrorActionPreference = 'Stop'

[Reflection.Assembly]::LoadFrom($CecilDll) | Out-Null

$resolver = [Mono.Cecil.DefaultAssemblyResolver]::new()
$resolver.AddSearchDirectory($BundleDir)
$reader = [Mono.Cecil.ReaderParameters]::new()
$reader.AssemblyResolver = $resolver
$asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($SourceDll, $reader)
$module = $asm.MainModule
$op = [Mono.Cecil.Cil.OpCodes]

function Ref($owner, $name, $returnType, $instance, $parameters = @()) {
    $result = [Mono.Cecil.MethodReference]::new($name, $returnType, $owner)
    $result.HasThis = $instance
    foreach ($type in $parameters) {
        $result.Parameters.Add([Mono.Cecil.ParameterDefinition]::new($type))
    }
    return $result
}

function Runtime-Type([string]$ns, [string]$name) {
    $type = $module.GetTypeReferences() | Where-Object FullName -eq "$ns.$name" | Select-Object -First 1
    if ($type) { return $type }
    return [Mono.Cecil.TypeReference]::new($ns, $name, $module, $module.TypeSystem.Object.Scope)
}

function Expand-ShortBranches($method) {
    foreach ($ins in $method.Body.Instructions) {
        if ($ins.OpCode.OperandType -ne [Mono.Cecil.Cil.OperandType]::ShortInlineBrTarget) { continue }
        $name = $ins.OpCode.Name.Substring(0, $ins.OpCode.Name.Length - 2).Replace('.', '_')
        $field = [Mono.Cecil.Cil.OpCodes].GetFields() | Where-Object { $_.Name -ieq $name } | Select-Object -First 1
        if (!$field) { throw "Cannot expand $($ins.OpCode.Name) in $($method.FullName)" }
        $ins.OpCode = $field.GetValue($null)
    }
}

# 1. Verify existing acceleration patches are intact before making any edits.
$mslType = $module.Types | Where-Object FullName -eq 'ModShardLauncher.Msl'
foreach ($required in @('GetFastDecompileContext', 'ResetFastDecompileContext', 'DecompileLastGml', 'ClearLastGml')) {
    if (!($mslType.Methods | Where-Object Name -eq $required)) {
        throw "Expected existing acceleration method missing: ModShardLauncher.Msl::$required"
    }
}

# 2. Replace embedded MslLogWindow.dll resource with MslWorkbench.dll.
$oldRes = $module.Resources | Where-Object Name -eq 'MslLogWindow.dll'
if ($oldRes) {
    [void]$module.Resources.Remove($oldRes)
}
$existingWb = $module.Resources | Where-Object Name -eq 'MslWorkbench.dll'
if ($existingWb) {
    [void]$module.Resources.Remove($existingWb)
}
$wbPayload = [IO.File]::ReadAllBytes([IO.Path]::GetFullPath($WorkbenchDll))
$module.Resources.Add([Mono.Cecil.EmbeddedResource]::new('MslWorkbench.dll', [Mono.Cecil.ManifestResourceAttributes]::Private, $wbPayload))

# 3. Rewrite Main.AttachLogViewer() to load MslWorkbench.dll and call MslWorkbench.WorkbenchApp.Attach(this).
$main = $module.Types | Where-Object FullName -eq 'ModShardLauncher.Main'
$attach = $main.Methods | Where-Object Name -eq 'AttachLogViewer'
if (!$attach) { throw 'Expected Main.AttachLogViewer method from MSL-log-ui base.' }

$s = $module.TypeSystem.String
$v = $module.TypeSystem.Void
$o = $module.TypeSystem.Object
$bytes = [Mono.Cecil.ArrayType]::new($module.TypeSystem.Byte)
$objects = [Mono.Cecil.ArrayType]::new($o)
$asmType = Runtime-Type System.Reflection Assembly
$methodInfo = Runtime-Type System.Reflection MethodInfo
$methodBase = Runtime-Type System.Reflection MethodBase
$typeType = Runtime-Type System Type
$streamType = Runtime-Type System.IO Stream
$binaryReader = Runtime-Type System.IO BinaryReader
$logError = $module.GetMemberReferences() | Where-Object FullName -eq 'System.Void Serilog.Log::Error(System.Exception,System.String)' | Select-Object -First 1
if (!$logError) { throw 'Could not resolve Serilog.Log::Error(Exception, string)' }

$attach.Body.Instructions.Clear()
$attach.Body.Variables.Clear()
$attach.Body.ExceptionHandlers.Clear()
$attach.Body.InitLocals = $true

$localReader = [Mono.Cecil.Cil.VariableDefinition]::new($binaryReader)
$localData = [Mono.Cecil.Cil.VariableDefinition]::new($bytes)
$attach.Body.Variables.Add($localReader)
$attach.Body.Variables.Add($localData)

$il = $attach.Body.GetILProcessor()
$first = [Mono.Cecil.Cil.Instruction]::Create($op::Call, (Ref $asmType 'GetExecutingAssembly' $asmType $false))
$il.Append($first)
$il.Emit($op::Ldstr, 'MslWorkbench.dll')
$il.Emit($op::Callvirt, (Ref $asmType 'GetManifestResourceStream' $streamType $true @($s)))
$il.Emit($op::Newobj, (Ref $binaryReader '.ctor' $v $true @($streamType)))
$il.Emit($op::Stloc, $localReader)
$il.Emit($op::Ldloc, $localReader)
$il.Emit($op::Ldc_I4, [int]$wbPayload.Length)
$il.Emit($op::Callvirt, (Ref $binaryReader 'ReadBytes' $bytes $true @($module.TypeSystem.Int32)))
$il.Emit($op::Stloc, $localData)
$il.Emit($op::Ldloc, $localReader)
$il.Emit($op::Callvirt, (Ref $binaryReader 'Close' $v $true))
$il.Emit($op::Ldloc, $localData)
$il.Emit($op::Call, (Ref $asmType 'Load' $asmType $false @($bytes)))
$il.Emit($op::Ldstr, 'MslWorkbench.WorkbenchApp')
$il.Emit($op::Callvirt, (Ref $asmType 'GetType' $typeType $true @($s)))
$il.Emit($op::Ldstr, 'Attach')
$il.Emit($op::Callvirt, (Ref $typeType 'GetMethod' $methodInfo $true @($s)))
$il.Emit($op::Ldnull)
$il.Emit($op::Ldc_I4_1)
$il.Emit($op::Newarr, $o)
$il.Emit($op::Dup)
$il.Emit($op::Ldc_I4_0)
$il.Emit($op::Ldarg_0)
$il.Emit($op::Stelem_Ref)
$il.Emit($op::Callvirt, (Ref $methodBase 'Invoke' $o $true @($o, $objects)))
$il.Emit($op::Pop)
$finish = [Mono.Cecil.Cil.Instruction]::Create($op::Ret)
$il.Emit($op::Leave, $finish)

$onError = [Mono.Cecil.Cil.Instruction]::Create($op::Ldstr, 'Could not attach the workbench UI.')
$il.Append($onError)
$il.Emit($op::Call, $logError)
$il.Emit($op::Leave, $finish)
$il.Append($finish)

$eh = [Mono.Cecil.Cil.ExceptionHandler]::new([Mono.Cecil.Cil.ExceptionHandlerType]::Catch)
$eh.CatchType = Runtime-Type System Exception
$eh.TryStart = $first
$eh.TryEnd = $onError
$eh.HandlerStart = $onError
$eh.HandlerEnd = $finish
$attach.Body.ExceptionHandlers.Add($eh)

# 4. Patch ModFile.GetFile and ModFile.GetCode so missing/empty mod files throw clean exceptions
#    without touching WPF Application.Current.FindResource / MessageBox.Show / ModLoader.LoadFiles on worker threads.
$modFile = $module.Types | Where-Object FullName -eq 'ModShardLauncher.ModFile'
$modPathField = $modFile.Fields | Where-Object Name -eq 'Path'
$getFile = $modFile.Methods | Where-Object Name -eq 'GetFile'
$getCode = $modFile.Methods | Where-Object Name -eq 'GetCode'

$concat2 = $module.GetMemberReferences() | Where-Object FullName -eq 'System.String System.String::Concat(System.String,System.String)' | Select-Object -First 1
if (!$concat2) { $concat2 = Ref $s 'Concat' $s $false @($s, $s) }
$fnfCtor = $getFile.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -eq 'System.Void System.IO.FileNotFoundException::.ctor(System.String)' } | Select-Object -First 1 -ExpandProperty Operand
if (!$fnfCtor) { throw 'Could not locate FileNotFoundException..ctor(string) in ModFile.GetFile' }

# Patch ModFile.GetFile: replace Application.Current.FindResource..ret block in !isExisted branch with FileNotFoundException throw.
$gfAppCall = $getFile.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -eq 'System.Windows.Application System.Windows.Application::get_Current()' } | Select-Object -First 1
$gfRet = $null
if ($gfAppCall) {
    $cur = $gfAppCall
    while ($cur -ne $null) {
        if ($cur.OpCode.Name -eq 'ret') { $gfRet = $cur; break }
        $cur = $cur.Next
    }
}
if (!$gfAppCall -or !$gfRet) { throw 'Unexpected IL structure in ModFile.GetFile' }

$gfIl = $getFile.Body.GetILProcessor()
$afterRet = $gfRet.Next
$cur = $gfAppCall
$toRemove = New-Object System.Collections.Generic.List[Mono.Cecil.Cil.Instruction]
while ($cur -ne $null -and $cur -ne $afterRet) {
    $toRemove.Add($cur)
    $cur = $cur.Next
}
foreach ($ins in $toRemove) {
    $gfIl.Remove($ins)
}
foreach ($ins in @(
    [Mono.Cecil.Cil.Instruction]::Create($op::Ldstr, 'Mod file missing on disk: '),
    [Mono.Cecil.Cil.Instruction]::Create($op::Ldarg_0),
    [Mono.Cecil.Cil.Instruction]::Create($op::Ldfld, $modPathField),
    [Mono.Cecil.Cil.Instruction]::Create($op::Call, $concat2),
    [Mono.Cecil.Cil.Instruction]::Create($op::Newobj, $fnfCtor),
    [Mono.Cecil.Cil.Instruction]::Create($op::Throw)
)) {
    $gfIl.InsertBefore($afterRet, $ins)
}
Expand-ShortBranches $getFile

# Patch ModFile.GetCode: remove Application.Current.FindResource..MessageBox.Show..pop before ArgumentException throw.
$gcAppCall = $getCode.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -eq 'System.Windows.Application System.Windows.Application::get_Current()' } | Select-Object -First 1
$gcMsgBox = $getCode.Body.Instructions | Where-Object { $_.Operand -is [Mono.Cecil.MethodReference] -and $_.Operand.FullName -eq 'System.Windows.MessageBoxResult System.Windows.MessageBox::Show(System.String)' } | Select-Object -First 1
if (!$gcAppCall -or !$gcMsgBox -or $gcMsgBox.Next.OpCode.Name -ne 'pop') {
    throw 'Unexpected IL structure in ModFile.GetCode'
}
$cur = $gcAppCall
$endPop = $gcMsgBox.Next
while ($cur -ne $null) {
    $next = $cur.Next
    $cur.OpCode = $op::Nop
    $cur.Operand = $null
    if ($cur -eq $endPop) { break }
    $cur = $next
}
Expand-ShortBranches $getCode

$asm.Write($DestinationDll)
$asm.Dispose()
$resolver.Dispose()
Write-Output "Patched ModShardLauncher.dll -> $DestinationDll (embedded MslWorkbench.dll, thread-safe ModFile error paths, preserved all acceleration caches)."
