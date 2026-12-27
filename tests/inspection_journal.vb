Option Strict On
Option Infer On
Imports System
Imports System.IO
Imports System.Reflection
Imports NXOpen
Imports Map = System.Collections.Generic.Dictionary(Of String, Object)
Imports Items = System.Collections.Generic.List(Of Object)

Module InspectionJournal
    Private executor As Object

    Private Function Run(name As String, args As Map) As Map
        Return DirectCast(executor.GetType().GetMethod("Execute").Invoke(
            executor, New Object() {name, args}), Map)
    End Function

    Private Sub Check(value As Object, expected As Double, tolerance As Double)
        If Not (Math.Abs(CDbl(value) - expected) <= tolerance) Then
            Throw New Exception("Unexpected value " & value.ToString())
        End If
    End Sub

    Private Sub Trace(log As String, label As String, nx As Session, work As Part)
        File.AppendAllText(log, label & " modified=" & work.IsModified.ToString() &
            " mark=" & nx.NewestVisibleUndoMark.ToString() &
            " origin=" & work.WCS.Origin.X.ToString("R") &
            " xy=" & work.WCS.CoordinateSystem.Orientation.Element.Xy.ToString("R") & vbCrLf)
    End Sub

    Sub Main()
        Dim nx As Session = Session.GetSession()
        If Not nx.IsBatch OrElse nx.Parts.Work IsNot Nothing Then Throw New Exception("Batch only")
        Dim root As String = Environment.GetEnvironmentVariable("NX_MCP_WORKSPACE")
        If String.IsNullOrEmpty(root) OrElse Not Path.IsPathRooted(root) Then Throw New Exception("Workspace")
        Dim log As String = Path.Combine(root, "result.txt")
        If File.Exists(log) Then Throw New Exception("Use a fresh workspace")
        Try
            Dim version As String = nx.GetEnvironmentVariableValue("UGII_VERSION")
            File.AppendAllText(log, version & vbCrLf)
            Dim dll As Assembly = Assembly.LoadFrom(Path.Combine(root, "NxMcpGuiBridge.dll"))
            Dim ns As String = "NxMcp.GuiBridge."
            Dim workspace As Object = Activator.CreateInstance(
                dll.GetType(ns & "Workspace"), New Object() {root})
            executor = Activator.CreateInstance(
                dll.GetType(ns & "Executor"), New Object() {nx, version, workspace})
            For Each units As String In New String() {"mm", "inch"}
                Dim dest As String = Path.Combine(root, units & ".prt")
                If File.Exists(dest) Then Throw New Exception("Existing part")
                Dim scale As Double = If(units = "mm", 1.0, 1.0 / 25.4)
                Dim work As Part = nx.Parts.NewDisplay(dest,
                    If(units = "mm", Part.Units.Millimeters, Part.Units.Inches))
                For Each x As Double In New Double() {0.0, 23.0}
                    Dim sketch As Map = DirectCast(Run("nx_create_sketch", New Map())("object"), Map)
                    Dim args As New Map From {{"sketch_id", sketch("id")}}
                    args("corner1") = New Map From {{"x", x * scale}, {"y", 0.0}}
                    args("corner2") = New Map From {{"x", (x+20) * scale}, {"y", 10 * scale}}
                    Run("nx_sketch_rectangle", args)
                    args = New Map From {{"sketch_id", sketch("id")}}
                    Run("nx_finish_sketch", args)
                    args("distance") = 12.5 * scale
                    Run("nx_extrude", args)
                Next
                Dim rotation As New Matrix3x3 With {.Xy=1.0, .Yx=-1.0, .Zz=1.0}
                work.WCS.SetOriginAndMatrix(New Point3d(1,2,3), rotation)
                Run("nx_save_part", New Map())
                Dim bodies As Items = DirectCast(Run("nx_list_bodies", New Map())("objects"), Items)
                Dim marks = nx.GetAllUndoMarks(Session.MarkVisibility.AnyVisibility)
                Dim ids As New Map From {{"body_id", DirectCast(bodies(0), Map)("id")}}
                Trace(log, "before", nx, work)
                Dim box = Run("nx_inspect_box", ids)
                Trace(log, "box", nx, work)
                Dim size As Map = DirectCast(box("dimensions"), Map)
                Check(size("x"), 20*scale, 0.000001*scale)
                Check(size("y"), 10*scale, 0.000001*scale)
                Check(size("z"), 12.5*scale, 0.000001*scale)
                Dim volume = Run("nx_inspect_volume", ids)
                Trace(log, "volume", nx, work)
                Check(volume("volume"), 2500*scale^3, 0.001*scale^3)
                ids("other_body_id") = DirectCast(bodies(1), Map)("id")
                Dim gap = Run("nx_inspect_distance", ids)
                Trace(log, "distance", nx, work)
                Check(gap("distance"), 3*scale, 0.000001*scale)
                If CStr(box("units")) <> units OrElse CStr(volume("units")) <> units & "^3" OrElse
                    CStr(gap("units")) <> units Then Throw New Exception("Units")
                Dim after = nx.GetAllUndoMarks(Session.MarkVisibility.AnyVisibility)
                If after.Length <> marks.Length Then Throw New Exception("Undo count changed")
                For i As Integer = 0 To marks.Length - 1
                    If Not marks(i).Equals(after(i)) Then
                        Throw New Exception("Mark changed: " & marks(i).Id.ToString() & " " &
                            marks(i).Visibility.ToString() & " -> " & after(i).Id.ToString() &
                            " " & after(i).Visibility.ToString())
                    End If
                Next
                If work.IsModified OrElse
                    work.WCS.Origin.X <> 1 OrElse work.WCS.CoordinateSystem.Orientation.Element.Xy <> 1 Then
                    Throw New Exception("Inspection changed part, mark or WCS")
                End If
                File.AppendAllText(log, units & " volume=" & volume("volume").ToString() &
                    " distance=" & gap("distance").ToString() & vbCrLf)
                work.Close(BasePart.CloseWholeTree.False, BasePart.CloseModified.CloseModified, Nothing)
            Next
            File.AppendAllText(log, "PASS" & vbCrLf)
        Catch ex As Exception
            File.AppendAllText(log, ex.ToString())
            Throw
        End Try
    End Sub
End Module
