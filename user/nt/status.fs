module NtStatus

[<Measure>] type handle
[<Measure>] type access
[<Measure>] type status

let success = 0<status>
let timeout = 258<status>
let nameExists = 1073741824<status>
let invalidHandle = -1073741816<status>
let invalidParameter = -1073741811<status>
let accessDenied = -1073741790<status>
let nameNotFound = -1073741772<status>
let nameCollision = -1073741771<status>
let noResources = -1073741670<status>

let modify = 2<access>
let synchronize = 1048576<access>
let eventRights = 1048578<access>
