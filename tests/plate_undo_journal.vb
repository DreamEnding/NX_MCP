Option Strict On
Imports System
Imports System.IO
Imports System.Reflection
Imports NXOpen

Module PlateUndoJournal
    Sub Main()
        If Not Session.GetSession().IsBatch Then Throw New Exception("Batch only")
        Dim root As String = Environment.GetEnvironmentVariable("NX_MCP_WORKSPACE")
        If String.IsNullOrEmpty(root) OrElse Not Path.IsPathRooted(root) Then
            Throw New Exception("Missing workspace")
        End If
        Dim log As String = Path.Combine(root, "result.txt")
        If File.Exists(log) Then Throw New Exception("Use a fresh workspace")
        Try
            Dim nx As Session = Session.GetSession()
            If nx.Parts.Work IsNot Nothing Then Throw New Exception("Expected an empty session")
            Dim version As String = nx.GetEnvironmentVariableValue("UGII_VERSION")
            File.AppendAllText(log, "NX " & version & vbCrLf)
            Dim dll As Assembly = Assembly.LoadFrom(Path.Combine(root, "NxMcpGuiBridge.dll"))
            Dim ns As String = "NxMcp.GuiBridge."
            Dim workspace As Object = Activator.CreateInstance(
                dll.GetType(ns & "Workspace"), New Object() {root})
            Dim executor As Object = Activator.CreateInstance(
                dll.GetType(ns & "Executor"), New Object() {nx, version, workspace})
            Dim run As MethodInfo = executor.GetType().GetMethod(
                "RunPlate", BindingFlags.NonPublic Or BindingFlags.Instance)
            Dim parse As MethodInfo = dll.GetType(ns & "PlatePlan").GetMethod(
                "Parse", BindingFlags.NonPublic Or BindingFlags.Static)
            Dim plan As Object = parse.Invoke(Nothing, New Object() {"120", "80", "10", "9", "12"})
            Dim identities As New System.Collections.Generic.List(Of String)()
            Dim getId As MethodInfo = executor.GetType().GetMethod(
                "PartId", BindingFlags.NonPublic Or BindingFlags.Instance)
            For Each scenario As String In New String() {"original", "saved", "edit", "curve", "saved-curve", "expression"}
                Dim destination As String = Path.Combine(root, scenario & ".prt")
                If File.Exists(destination) Then Throw New Exception("Part already exists")
                Dim work As Part = nx.Parts.NewDisplay(destination, Part.Units.Millimeters)
                Dim identity As String = CStr(getId.Invoke(executor, New Object() {work}))
                If identities.Contains(identity) OrElse
                    CStr(getId.Invoke(executor, New Object() {nx.Parts.Work})) <> identity Then
                    Throw New Exception("Unstable or reused work part ID")
                End If
                identities.Add(identity)
                Dim originalFeatures As Integer = work.Features.ToArray().Length
                run.Invoke(executor, New Object() {work.Tag, plan, False})
                Dim holes As Integer = 0
                For Each feature As Features.Feature In work.Features
                    If feature.FeatureType = "SIMPLE HOLE" Then holes += 1
                Next
                File.AppendAllText(log, "Independent holes=" & holes.ToString() & vbCrLf)
                If holes <> 4 Then Throw New Exception("Expected four independent holes")
                Dim modified As Boolean = work.IsModified
                Dim marks As Integer = nx.GetAllUndoMarks(Session.MarkVisibility.AnyVisibility).Length
                Dim inventory As String = DirectCast(executor.GetType().GetMethod(
                    "ModelInventory", BindingFlags.NonPublic Or BindingFlags.Instance).Invoke(
                        executor, New Object() {work}), String)
                If Not inventory.Contains("SIMPLE HOLE") OrElse Not inventory.Contains("EXTRUDE") OrElse
                    Not inventory.Contains("=") OrElse work.IsModified <> modified OrElse
                    nx.GetAllUndoMarks(Session.MarkVisibility.AnyVisibility).Length <> marks Then
                    Throw New Exception("Model inventory missing or modified state")
                End If
                If scenario.StartsWith("saved") Then
                    Using status As PartSaveStatus = work.Save(
                            BasePart.SaveComponents.False, BasePart.CloseAfterSave.False)
                        If status IsNot Nothing AndAlso
                            (status.NumberUnsavedParts <> 0 OrElse status.NumberUnsavedObjects <> 0) Then
                            Throw New Exception("Save failed")
                        End If
                    End Using
                End If
                If scenario = "edit" Then nx.SetUndoMark(Session.MarkVisibility.Visible, "Manual edit")
                If scenario = "expression" Then work.Expressions.Create("user_parameter=42")
                If scenario = "edit" OrElse scenario.EndsWith("curve") Then
                    work.Curves.CreateLine(New Point3d(0, 0, 0), New Point3d(1, 2, 3))
                End If
                Dim before As Integer = work.Curves.ToArray().Length
                Dim rejected As Boolean = False
                Try
                    run.Invoke(executor, New Object() {work.Tag, plan, True})
                Catch ex As TargetInvocationException
                    If ex.InnerException.GetType().Name <> "NxToolError" Then Throw
                    rejected = True
                End Try
                Dim count As Integer = work.Bodies.ToArray().Length
                File.AppendAllText(log, scenario & " rejected=" & rejected.ToString() &
                    " bodies=" & count.ToString() & vbCrLf)
                If rejected AndAlso work.Curves.ToArray().Length <> before Then Throw New Exception("Curve lost")
                If Not rejected AndAlso (work.Features.ToArray().Length <> originalFeatures OrElse
                    work.Sketches.ToArray().Length <> 0) Then Throw New Exception("Baseline changed")
                If rejected <> (scenario <> "original") OrElse count <> If(rejected, 1, 0) Then
                    Throw New Exception(scenario)
                End If
                work.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, Nothing)
            Next
            Dim linked As Object = plan.GetType().GetMethod("WithExpressions",
                BindingFlags.NonPublic Or BindingFlags.Instance).Invoke(plan, Nothing)
            Dim resize As MethodInfo = executor.GetType().GetMethod(
                "ResizePlate", BindingFlags.NonPublic Or BindingFlags.Instance)
            Dim linkedPart As Part = nx.Parts.NewDisplay(Path.Combine(root, "linked.prt"), Part.Units.Millimeters)
            File.AppendAllText(log, CStr(run.Invoke(executor, New Object() {linkedPart.Tag, linked, False})) & vbCrLf)
            Dim larger As Object = parse.Invoke(Nothing, New Object() {"160", "80", "10", "9", "12"})
            larger = larger.GetType().GetMethod("WithExpressions",
                BindingFlags.NonPublic Or BindingFlags.Instance).Invoke(larger, Nothing)
            File.AppendAllText(log, CStr(resize.Invoke(executor, New Object() {linkedPart.Tag, linked, larger})) & vbCrLf)
            Dim found As Integer = 0
            For Each face As Face In linkedPart.Bodies.ToArray()(0).GetFaces()
                If face.SolidFaceType <> Face.FaceType.Cylindrical Then Continue For
                Dim kind, normal As Integer
                Dim pt(2), axis(2), box(5), radius, extra As Double
                NXOpen.UF.UFSession.GetUFSession().Modl.AskFaceData(face.Tag, kind, pt, axis, box, radius, extra, normal)
                If Math.Abs(Math.Abs(pt(0)) - 68) > 0.000001 OrElse
                    Math.Abs(Math.Abs(pt(1)) - 28) > 0.000001 Then Throw New Exception("Wrong center")
                found = found Or (1 << (If(pt(0)>0,1,0) + If(pt(1)>0,2,0)))
            Next
            If found <> 15 Then Throw New Exception("Missing holes")
            Dim mark As Session.UndoMarkId = nx.SetUndoMark(Session.MarkVisibility.Invisible, "Test user edit")
            For Each expr As Expression In linkedPart.Expressions
                If expr.Name = "nxp_thickness" Then expr.RightHandSide = "11"
            Next
            If nx.UpdateManager.DoUpdate(mark) <> 0 Then Throw New Exception("Manual edit failed")
            Dim changed As String = CStr(executor.GetType().GetMethod(
                "ModelInventory", BindingFlags.NonPublic Or BindingFlags.Instance).Invoke(
                    executor, New Object() {linkedPart}))
            If changed.Contains("120 × 80 × 10") Then Throw New Exception("Stale plate history shown as current")
            Try
                resize.Invoke(executor, New Object() {linkedPart.Tag, larger, linked})
                Throw New Exception("Stale plan accepted")
            Catch ex As TargetInvocationException
                If ex.InnerException.GetType().Name <> "NxToolError" Then Throw
            End Try
            For Each expr As Expression In linkedPart.Expressions
                If expr.Name = "nxp_thickness" AndAlso expr.Value <> 11 Then Throw New Exception("Manual edit lost")
            Next
            File.AppendAllText(log, "Resized centers verified, stale edit refused" & vbCrLf)
            Dim prepare As MethodInfo = executor.GetType().GetMethod(
                "PrepareCopy", BindingFlags.NonPublic Or BindingFlags.Instance)
            Try
                prepare.Invoke(executor, New Object() {linkedPart})
                Throw New Exception("Unsaved copy accepted")
            Catch ex As TargetInvocationException
                If ex.InnerException.GetType().Name <> "NxToolError" Then Throw
            End Try
            Using saved As PartSaveStatus = linkedPart.Save(BasePart.SaveComponents.False, BasePart.CloseAfterSave.False)
                If linkedPart.IsModified Then Throw New Exception("Save failed")
            End Using
            Dim copy As Object = prepare.Invoke(executor, New Object() {linkedPart})
            Dim writeCopy As MethodInfo = executor.GetType().GetMethod(
                "WriteCopy", BindingFlags.NonPublic Or BindingFlags.Instance)
            Dim copyPath As String = CStr(writeCopy.Invoke(executor, New Object() {copy}))
            Try
                writeCopy.Invoke(executor, New Object() {copy})
                Throw New Exception("Replaced existing copy")
            Catch ex As TargetInvocationException
                If ex.InnerException.GetType().Name <> "NxToolError" Then Throw
            End Try
            linkedPart.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, Nothing)
            Dim loaded As PartLoadStatus = Nothing
            Dim reopened As Part = DirectCast(nx.Parts.OpenBaseDisplay(copyPath, loaded), Part)
            If loaded IsNot Nothing Then loaded.Dispose()
            Dim restored As Object = parse.Invoke(Nothing, New Object() {"160", "80", "11", "9", "12"})
            Dim verify As MethodInfo = executor.GetType().GetMethod(
                "VerifyPlate", BindingFlags.NonPublic Or BindingFlags.Static)
            File.AppendAllText(log, "Copy " & CStr(verify.Invoke(Nothing, New Object() {
                reopened, reopened.Bodies.ToArray(), restored})) & vbCrLf)
            reopened.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, Nothing)
            File.AppendAllText(log, "PASS" & vbCrLf)
        Catch ex As Exception
            File.AppendAllText(log, ex.ToString())
            Throw
        End Try
    End Sub
End Module
