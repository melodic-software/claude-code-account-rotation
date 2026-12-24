. as $root
| ($target_side | ascii_downcase) as $want
| (($root.localSide // "") | ascii_downcase) as $local_side
| def side_matches:
    ((.side // "") | ascii_downcase) as $s
    | if $want != "" then
        $s == $want
      elif $local_side != "" and $s != "" then
        $s == $local_side
      else
        true
      end;
def is_local_entry:
    .isLocal == true
    or (($root.machineId != null) and (.machineId == $root.machineId))
    or (.machineId == "local");
(
  first(
    .activeSides[]?
    | select(is_local_entry and side_matches)
    | .account // .email
    | select(type == "string" and length > 0)
  )
  // first(
    .sides[]?
    | select((.isLocal == true or .current == true) and side_matches)
    | .account // .email
    | select(type == "string" and length > 0)
  )
  // (
    if ($want == "" or $local_side == $want) then
      .activeAccount
      // (if (.liveAccount | type) == "object" then .liveAccount.email else .liveAccount end)
      // .live.email
    else
      empty
    end
  )
  // empty
)
