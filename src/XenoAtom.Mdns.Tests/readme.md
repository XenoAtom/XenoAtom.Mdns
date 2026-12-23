# Tests of XenoAtom.Mdns

```sh
cd src
dotnet test -c Release
```

No test sends anything into the network of the PC.

## Random tests

A normal run takes the same few seeds each time. Two variables of the environment change that:

| Variable | Effect |
| :--- | :--- |
| `MDNS_FUZZ_MINUTES=30` | Each random test runs for this time, with new seeds. The result says how many inputs it had: add `--logger "console;verbosity=detailed"`. |
| `MDNS_FUZZ_SEED=123` | Repeats one seed. A test that fails says which one it was. |

They use at most 4 processors at the same time. Who changes how a message is read or answered runs `dotnet test -c Release --filter FuzzTests` for at least 30 minutes.

## Checks with other implementations

They are run by hand, because each one needs a certain computer. Who changes what is asked, answered or announced runs both of them. They take about a minute, and each line of their output is one check.

| Program | Checks | Needs |
| :--- | :--- | :--- |
| `eng/interop/run.sh` | Avahi and python-zeroconf find us, and we find them: both IP versions, names that are taken, cables and cards that come and go, two of ours beside Avahi on one machine, and a strict firewall. All of it is in network namespaces of its own. | Linux with `apk`, such as Alpine in WSL, and root |
| `eng/interop/Windows.cs` | The same with the mDNS service of Windows, over the virtual card between Windows and WSL. | Windows with WSL |

The last run was with Avahi 0.8, python-zeroconf 0.74.0 and Windows 10.0.26300, and all checks passed.

## The rules of RFC 6762 (mDNS)

Each rule that uses MUST or SHOULD is here, with the tests that check it. `RuleTableTests` checks that these tests exist. `WireInspector` means that it is checked for **every message** that the library sends in any test with the network in memory, also in the random ones.

A row that begins with **Not done** says why. In these rows, "our browser" is one that asks from a free port: a simple client in the words of section 5.1, and not a "compliant querier".

### Names and questions

| Section | Rule | Test, or why not |
| :--- | :--- | :--- |
| 2, 8.1 | A name is only used after asking whether it is free. | `WireInspector`, `Nothing_is_answered_before_the_name_is_ours`, `Service_does_not_point_to_a_machine_whose_name_is_not_ours` |
| 2 | Several machines may answer for the same name when their records are the same. | `Our_records_from_another_one_are_no_conflict`, `Same_records_are_no_conflict` |
| 3 | A machine that loses its name stops to use it, and takes another one. | `Name_that_is_taken_becomes_the_next_one`, `Other_data_for_our_name_is_a_conflict` |
| 3, 4 | Questions for `.local` and for the addresses of a cable go to the group. | `WireInspector`. We ask for nothing else, also when a service says that it is somewhere else: `Nothing_outside_of_local_is_asked_for` |
| 5 | A responder can also ask, to find out whether a name is free. | `Start_asks_three_times_and_announces_three_times` |
| 5.1 | A simple client does not ask from port 5353. | `WireInspector` |
| 5.2 | The first question of a series waits for 20 to 120 ms. | `Questions_become_rare`. A single search does not wait, because a person does. |
| 5.2 | At least one second between the first two questions, and each pause is twice as long. | `Questions_become_rare`, `Name_that_nobody_has_is_asked_three_times_in_three_seconds` |
| 5.2 | The pauses grow up to 60 minutes. | **Not done:** they grow up to `WatchInterval`. Our browser does not hear when a service comes or goes, so it has to ask. The program can choose up to an hour. |
| 5.2 | A question that is repeated contains the known answers. | **Not done:** our browser asks again to hear whether a service is still there. When it says what it knows, no answer comes, as if the service was gone. The answers only go to the one who asks, so they do not disturb the others. |
| 5.2, 10.4, 10.5 | The cache: when a record is asked for again, when it ends, and what is a hint that it is wrong. | **Not done:** there is no cache. The browser knows only what was answered to its own questions, and asks for each service in each round: `Lost_answers_do_not_remove_a_service`, `Changes_are_seen_in_time`, `Addresses_of_a_kind_that_is_gone_are_left_out`, `Addresses_stay_when_two_of_three_answers_are_lost`, `What_nobody_tells_any_more_is_left_out`, `Text_and_addresses_stay_when_they_are_lost_for_a_whole_round`, `Text_that_comes_late_is_seen` |
| 5.2 | A compliant querier asks from port 5353 and listens there. | **Not done:** our browser is a simple client (5.1). So it needs no right to use the port, and works beside every other program that does. |
| 5.4 | The bit for a direct answer is only set in the first questions. | **Not done:** a simple client gets a direct answer in any case, but Windows gives it only for the bit. So each question of our browser is in its message twice, without the bit and with it: `Machine_that_knows_only_one_kind_of_question_is_found`. The questions of a responder never have it, see 8.1. |
| 5.4 | A question with this bit gets a direct answer, when the group got the record in the last quarter of its lifetime. | `Direct_answer_is_given_when_all_know_the_record`, `Direct_answer_after_a_long_question_is_given_when_all_know_the_record`, `Record_that_is_wanted_in_both_ways_goes_to_the_group`, `Record_with_a_short_life_is_announced_again` |
| 5.5 | A question that was sent directly to us is answered in the same way. | `Question_that_comes_directly_is_answered`. On Linux, such questions do not reach us: the socket only listens to the group, so that it takes nothing away from the other programs. |
| 5.5, 11 | A direct question from another network is ignored. | `Asker_from_another_network_gets_no_direct_answer`, `Network_of_a_card_is_known` |

### Answers

| Section | Rule | Test, or why not |
| :--- | :--- | :--- |
| 6 | We answer only with our own records, never with what others have said. | `WireInspector`, `What_we_do_not_know_is_not_answered` |
| 6 | The class counts too. | `Class_has_to_be_ours` |
| 6 | An answer is never empty and never an error. | `WireInspector`, `What_we_do_not_know_is_not_answered` |
| 6, 6.1 | A name that is ours, with a type that we do not have, gets the answer that there is none. | `Missing_kind_of_address_is_told`, `Simple_client_hears_that_there_is_no_such_record` |
| 6 | An answer to the group has no questions. When we receive one with questions, they are ignored. | `WireInspector`, `Responders_survive_everything` |
| 6 | An answer comes at once when only we can give it. | `Question_that_only_we_can_answer_is_answered_at_once` |
| 6 | It waits for 20 to 120 ms when others can answer too. | `Question_for_a_type_gets_the_service_and_all_that_is_needed_to_connect`, `Direct_answer_for_a_type_waits_too`, `Simple_client_waits_for_a_type_like_the_others`, `Answer_that_others_have_too_does_not_go_early_with_another_one` |
| 6, 7.2, 18.5 | It waits for 400 to 500 ms when the asker says that more known answers follow. | `Known_records_can_come_in_several_messages` |
| 6 | Answers come from port 5353. Those from another port are ignored. | `WireInspector`, `Answer_from_another_port_is_no_conflict`, `Other_answers_do_not_count` |
| 6 | Answers go to the group, except for those who want or need a direct one. | `WireInspector` |
| 6 | Direct answers count only when they belong to a question that was asked not long ago. | `Other_answers_do_not_count`, `Late_answer_does_not_count`. We wait for 5 seconds instead of the 2 of the example, for slow machines. On Linux, a responder gets no direct answers. On Windows it cannot tell them from the others, and takes them as if all had heard them. |
| 6 | The group gets each record at most once in a second. | `WireInspector`, `Record_is_sent_once_in_a_second`, `One_who_disputes_our_records_does_not_make_us_loud`. A goodbye counts too, but another record does not: `Service_that_is_back_at_once_is_not_told_too_early`, `What_is_new_does_not_wait_for_what_was_told_before` |
| 6, 8.1 | Who asks whether our name is free gets a quick answer. | `Name_is_defended_after_a_quarter_of_a_second`, `Machine_that_starts_with_the_same_name_hears_it_before_its_second_question`, `One_who_wants_several_names_hears_at_once_that_one_is_ours`. Who wants another name does not: `Question_with_other_wishes_is_no_question_for_our_name` |
| 6.1 | The record that lists the types (NSEC) has the short form, with the own name, and without itself. | `WireInspector`, `Types_are_written_as_bits` |
| 6.1 | A type above 255 does not fit into the short form. | We have no record with such a type. |
| 6.1 | An NSEC record with another next name is not refused, and one that cannot be read does not make the message invalid. | `List_of_types_that_nobody_understands_is_only_another_one`, `List_with_more_types_than_ours_is_another_one` |
| 6.1 | Its lifetime is the one that the missing record would have. | `WireInspector` |
| 6.1 | We only say that there is no record when the name is ours. | `WireInspector`, `What_we_do_not_know_is_not_answered` |
| 6.2, 14 | An answer has all addresses of the card where it is sent, and none of another one. | `WireInspector`, `Each_network_gets_the_addresses_of_its_card`, `All_addresses_are_sent_when_one_is_missing`, `Many_addresses_are_all_told` |
| 6.2 | The addresses of the other kind are added, or that there are none. | `Addresses_of_the_other_kind_are_added`, `Missing_kind_of_address_is_told` |
| 6.2 | One who handles IPv4 and IPv6 as two cards does not say that there are no addresses of the other kind. | `Addresses_of_the_other_kind_are_added`. The records are the same for both. |
| 6.3 | Several questions in one message are all answered, after a pause. | `Message_with_two_questions_gets_one_answer_later` |
| 6.4 | Several answers go together in one message, which can wait up to 500 ms for it. | `Answers_for_several_go_together`. Each one waits only for its random time, and takes along all others that wait. |
| 6.5 | A question for all types gets all records. | `Question_for_all_types_gets_all_records` |
| 6.6 | Another one sends our record with a lifetime that is too short: we send it again. | `Record_with_a_short_life_is_announced_again` |
| 6.7 | A simple client gets a conventional direct answer, with its number and its question, without the cache-flush bit, and with a lifetime of at most 10 seconds. | `WireInspector`, `Simple_client_gets_a_conventional_answer`. We answer and repeat at most 10 questions, and only those that fit into 512 bytes: `Many_questions_of_a_simple_client_are_not_all_answered`, `Long_questions_of_a_simple_client_leave_room_for_the_answer` |
| 7.1 | What the asker knows is not sent, unless half of its lifetime is over. | `Record_that_the_asker_knows_is_left_out`, `Other_records_do_not_suppress_the_answer` |
| 7.1 | What others say that they know is not remembered. | We remember nothing of others: `What_does_not_concern_us_needs_no_memory` |
| 7.2 | A list of known answers can come in several messages, and each one gives more time. | `Known_records_can_come_in_several_messages`, `Asker_that_never_ends_gets_its_answer`, `Number_of_answers_that_wait_has_a_limit` |
| 7.1, 7.2 | How such a list is sent. | **Not done:** we send none, see 5.2. |
| 7.3 | A question that another one has just asked is not asked again. | **Not done:** our browser does not hear the others, and they would not send it their answers. |
| 7.4 | An answer that another one has just given is not given again. | `Answer_that_another_one_gives_is_not_given_again`, `Answer_of_another_one_counts_when_it_is_as_good_as_ours`. Only for the list of types, because no other machine has our other records. |

### Start, changes and conflicts

| Section | Rule | Test, or why not |
| :--- | :--- | :--- |
| 8 | We ask and announce again after the start, after sleep, and when the network can have changed. | `Card_that_comes_later_is_used`, `Card_in_another_network_asks_again`, `Card_that_cannot_send_begins_again`, `Computer_that_has_slept_asks_again`, `Clock_stands_still_while_the_computer_sleeps`. After sleep, we begin with the first message that arrives. As long as nobody says anything, nobody needs our name. |
| 8.1 | Three questions with 250 ms between them, for all types of the name. | `WireInspector`, `Start_asks_three_times_and_announces_three_times`, `First_question_waits_for_a_random_time` |
| 8.1 | These questions want a direct answer. | **Not done:** several programs share the port, and on Linux a direct answer reaches only one of them. That is often not the one that has asked, and it would not hear that the name is taken. Without the bit, the answer goes to all. |
| 8.1 | What we know from before does not count, and neither does an answer that came before the first question. | `Answer_before_the_first_question_does_not_count` |
| 8.1 | Any record with this name is a conflict. The one who has it keeps it, and we take another one. | `Any_record_with_the_name_is_a_conflict`, `Name_that_is_taken_becomes_the_next_one` |
| 8.1 | After fifteen conflicts in ten seconds, at least five seconds between two attempts. | `After_many_conflicts_the_questions_become_rare`, `Names_that_are_disputed_again_and_again_are_asked_for_rarely`, `One_who_claims_every_name_does_not_stop_us` |
| 8.1 | No question when the name cannot be in use, or for a proxy. | We never know that, and are no proxy. |
| 8.2 | Two machines ask at the same moment: the records are compared without compressed names, and one of them wins. | `Records_are_compared_as_in_the_standard`, `One_of_two_questions_wins`, `Address_of_ours_in_the_question_of_another_machine_counts_too`, `Question_from_another_port_does_not_take_the_name`, `Question_of_a_machine_with_many_addresses_has_those_that_fit`, `Two_machines_that_start_at_the_same_moment_get_two_names` |
| 8.3 | All records are announced at least twice, one second apart. | `Start_asks_three_times_and_announces_three_times`, `Service_that_is_added_later_is_asked_for_alone`, `Announcement_is_repeated_when_another_one_says_the_same` |
| 8.3 | No announcement without a reason, and never regularly. | `Nothing_happens_when_nobody_asks`, `Same_cards_change_nothing` |
| 8.4 | New data is announced again. | `New_text_is_announced_without_a_question`, `New_address_is_announced_and_the_name_stays` |
| 8.4 | Old data of shared records gets a goodbye, that of our own ones does not. | `Removed_service_says_goodbye_twice`, `Old_text_is_not_sent_any_more`. When no new data replaces it, it gets a goodbye too: `Last_address_of_a_kind_is_taken_back` |
| 8.4 | At most ten changes in a minute. | `Text_that_changes_often_is_announced_ten_times_in_a_minute` |
| 9 | A conflict that is seen later: we ask again, and one of both gets another name. | `Other_data_for_our_name_is_a_conflict`, `Two_networks_are_connected_and_both_have_the_name`, `Two_networks_are_connected_and_only_simple_clients_ask`, `Hundred_machines_in_a_bad_network_get_names_of_their_own` |
| 9 | A name that is taken gets a number, or its number is counted up, until one is free. The new one is stored, and a person is told. | `Name_that_is_taken_becomes_the_next_one`, `Number_is_added`, `Free_name_is_found_soon_when_very_many_are_taken`. The program hears of it, and stores it: `Program_hears_of_each_change`, [Names](../../doc/announce.md#names) |
| 10 | 120 seconds for records with the name of a machine, 75 minutes for the others. | `WireInspector` |
| 10.1 | A goodbye when we end. | `Responder_says_goodbye`, `Removed_service_says_goodbye_twice`, `Card_that_goes_while_the_socket_works_says_goodbye`, `Card_in_the_same_network_corrects_what_the_other_one_says` |
| 10.1 | A record with a goodbye ends one second later, so that another machine that also has it can say so. | **Not done:** at once. Our browser keeps the services of each machine apart, so a goodbye ends only those of the one that has sent it: `Goodbye_that_arrives_counts_at_once` |
| 10.2 | After an interruption, we ask first and then announce. | `Card_that_cannot_send_begins_again`, `Computer_that_has_slept_asks_again` |
| 10.2 | All records with the same name and type are sent together. | `WireInspector`, `Many_addresses_are_all_told`, `Addresses_of_a_name_go_together` |
| 10.2 | The cache-flush bit is on all records that only we have, and never on shared ones, in questions, or for simple clients. | `WireInspector` |

### Networks and messages

| Section | Rule | Test, or why not |
| :--- | :--- | :--- |
| 11 | All messages are sent with a TTL of 255. | `Messages_have_the_largest_lifetime` |
| 11 | Answers count only when they come from this network. | `Other_answers_do_not_count`. A responder on Linux also accepts what was sent to the group from an address that does not fit, as the RFC wants it. On Windows it cannot see where a message was sent, and ignores these. |
| 11 | No answer that the other one would ignore, because it is in another network. | `WireInspector`, `Asker_from_another_network_gets_no_direct_answer`, `Answer_that_waits_does_not_leave_the_network` |
| 13, 21, 22.1 | Which names a system resolves with mDNS. | We resolve no names for others. |
| 14 | A name is defended on all cards. | `Conflict_on_one_card_changes_the_name_on_all`, `Two_cards_in_the_same_network_are_no_conflict`, `Card_in_the_same_network_corrects_what_the_other_one_says` |
| 15.1 | The port is shared with other programs. | `Two_responders_share_the_port` |
| 16 | Names are composed UTF-8 without a byte order mark. One that is there is a character like others. | `Service_name_is_normalized`, `Service_refuses_half_a_character`, `Names_keep_every_character` |
| 17 | A record that does not fit into a packet goes alone. Large records should be avoided. | `WireInspector`, `Large_record_goes_alone`, `Text_that_does_not_fit_is_left_out_of_the_question`, `Service_refuses_a_text` |
| 17 | No message has more than 9,000 bytes. | `Message_has_9000_bytes_at_most` |
| 18.1 | We look at all answers, whatever their number is. | `Other_data_for_our_name_is_a_conflict` for the responder. Our browser knows its direct answers by the number, or by the number 0, which Windows gives them, for 5 seconds after a question: `Other_answers_do_not_count`, `Late_answer_does_not_count` |
| 18.1 | The number is 0 in all messages to the group, and the one of the question for simple clients. | `WireInspector`. The questions of our browser have a random one, as those of all simple clients. |
| 18.2 to 18.11 | The flags of what we send. | `WireInspector` |
| 18.3, 18.11 | A message with another operation or with an error is ignored. | `Other_messages_are_ignored`, `Kind_of_message_is_known` |
| 18.4 to 18.10 | The other flags are ignored. | `Flags_that_have_no_meaning_are_ignored`, `Kind_of_message_is_known` |
| 18.5 | What does not fit into an answer for a simple client is asked for again with TCP. | **Not done:** the answer comes in several messages instead, because no responder of mDNS answers with TCP: `Simple_client_gets_many_services_in_several_messages` |
| 18.14 | Names are compressed where it is allowed, and nowhere else. | `Message_is_written_byte_by_byte`, `Question_is_written_byte_by_byte`, `Pointer_keeps_upper_and_lower_case` |
| 18.14 | Compressed names are read everywhere. | `Names_of_RFC_1035_are_read`, `Message_is_read`, `Reading_never_fails` |
| 18.14 | The name in an SRV record is not compressed for a simple client. | `Simple_client_gets_a_complete_name_of_the_host` |
| C | Names can have 255 bytes and the zero at the end. | `Name_has_255_bytes_at_most` |

## The rules of RFC 6763 (DNS-SD)

| Section | Rule | Test, or why not |
| :--- | :--- | :--- |
| 4.1.1 | The name of a service has no control characters, and can have all others. | `Service_refuses_a_name`, `Service_accepts_names_for_people`, `Names_that_nobody_can_show_are_left_out`, `Names_keep_every_character` |
| 4.1.1, D | A person can choose the name, does not have to, and it is short and without a serial number. | The program chooses it. A name that is taken gets a number: `Number_is_added` |
| 4.3 | A dot in a name does not end it. | `Service_accepts_names_for_people`, `Names_keep_every_character` |
| 5 | Of several SRV records, the one with the lowest priority counts. With the same priority, each one is chosen as often as its weight says. | `Machine_with_the_lowest_priority_counts`, `Machines_with_the_same_priority_are_chosen_by_their_weight`. For one service, a program always chooses the same one, so that the list does not change without a reason. |
| 5 | The host of a service can be another machine than the one that tells the service. | `Service_can_be_on_another_machine_than_the_one_that_tells_it`, `What_a_machine_says_about_itself_counts_before_what_others_say`, `What_others_say_counts_when_a_machine_tells_nothing_useful`, `Two_machines_can_tell_services_of_a_third_one`, `Address_that_another_machine_tells_is_followed` |
| 5 | Priority and weight are 0 in what we send. | `Message_is_written_byte_by_byte` |
| 6 | Every service has a text, also an empty one. | `Question_for_a_type_gets_the_service_and_all_that_is_needed_to_connect` |
| 6.1 | An empty text is one zero byte. For the reader, no record and an empty one are the same. | `Text_is_written`, `Text_is_read_as_the_standard_says`, `Service_without_a_text_is_found_too` |
| 6.2 | At most 1,300 bytes. | `Service_refuses_a_text` |
| 6.3 | A key that nobody knows is ignored. | The program gets all of them: `Service_is_found_with_all_that_is_needed` |
| 6.3, 6.5, 6.7 | What an author puts into the text. | The program does it. |
| 6.4 | A key has at least one character, printable ASCII without `=`, and is there once. | `Text_entry_refuses_a_key`, `Service_refuses_a_text`, `Text_is_read_as_the_standard_says` |
| 6.4 | A key has at most nine characters. | The program chooses it. Longer ones are allowed, as many services have them. |
| 6.5 | No value and an empty one are different. | `Text_entry_tells_no_value_from_an_empty_one`, `Text_is_read_as_the_standard_says` |
| 7.1 | Subtypes. | `Subtypes_and_all_types_are_found`, `Subtype_finds_only_its_services`, `Service_that_leaves_a_subtype_is_removed`, `Subtype_stays_when_answers_are_lost` |
| 8 | A record for a service that is not there, to reserve a name. | We send none, and ignore those of others: `Port_0_is_no_service` |
| 9 | The list of all types in the network. | `Subtypes_and_all_types_are_found` |
| 11 | The domains in which to look. | Only `.local`. |
| 12 | An answer brings what the asker needs next. | `Question_for_a_type_gets_the_service_and_all_that_is_needed_to_connect`, `Service_is_found_with_all_that_is_needed` |
| 12 | A client also works with responders that do not do this. | `Parts_that_are_missing_are_asked_for`, `Many_services_of_one_machine_are_all_found` |
